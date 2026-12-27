use arti_client::{TorClient, config::TorClientConfigBuilder};
use std::fs::OpenOptions;
use std::future::{Future, poll_fn};
use std::io::{self, Read};
use std::path::PathBuf;
use std::pin::pin;
use std::process::ExitCode;
use std::sync::Arc;
use std::task::Poll;
use std::time::Duration;
use tokio::io::{AsyncRead, AsyncWrite, AsyncWriteExt, copy_bidirectional};
use tokio::net::windows::named_pipe::{ClientOptions, NamedPipeClient};
use tokio::runtime::Builder;
use tokio::sync::Semaphore;
use tokio::time::timeout;

const MARKET: (&str, u16) = ("api.exchange.coinbase.com", 443);
const CONNECT_TIMEOUT: Duration = Duration::from_secs(60);
const STREAM_TIMEOUT: Duration = Duration::from_secs(120);

// Input is a fixed-size pipe suffix. There is no host, port or URL argument.
fn pipe_name(input: &[u8; 32]) -> Option<String> {
    if !input.iter().all(u8::is_ascii_hexdigit) {
        return None;
    }
    let name = std::str::from_utf8(input).ok()?;
    Some(format!(r"\\.\pipe\zec-market-{name}"))
}

fn reject_busy(name: &str) {
    // Open and immediately drop the local pipe so the caller sees EOF right away
    // instead of hanging until WaitForConnectionAsync times out or tearing down active streams.
    let _ = OpenOptions::new().read(true).write(true).open(name);
}

async fn wait_pipe_closed(pipe: &NamedPipeClient) {
    let mut buf = [0u8; 1];
    loop {
        if pipe.readable().await.is_err() {
            return;
        }
        match pipe.try_read(&mut buf) {
            Ok(_) => return,
            Err(err) if err.kind() == io::ErrorKind::WouldBlock => continue,
            Err(_) => return,
        }
    }
}

async fn connect_until_closed<F, S, E>(
    pipe: &NamedPipeClient,
    limit: Duration,
    connect: F,
) -> Option<S>
where
    F: Future<Output = Result<S, E>>,
{
    let mut dial = pin!(timeout(limit, connect));
    let mut closed = pin!(wait_pipe_closed(pipe));
    poll_fn(|cx| {
        if let Poll::Ready(()) = closed.as_mut().poll(cx) {
            return Poll::Ready(None);
        }
        match dial.as_mut().poll(cx) {
            Poll::Ready(Ok(Ok(stream))) => Poll::Ready(Some(stream)),
            Poll::Ready(_) => Poll::Ready(None),
            Poll::Pending => Poll::Pending,
        }
    })
    .await
}

async fn relay_bounded<A, B>(mut pipe: A, mut stream: B, limit: Duration) -> bool
where
    A: AsyncRead + AsyncWrite + Unpin,
    B: AsyncRead + AsyncWrite + Unpin,
{
    if pipe.write_all(&[1]).await.is_err() {
        return false;
    }
    timeout(limit, copy_bidirectional(&mut pipe, &mut stream))
        .await
        .is_ok()
}

fn serve() -> Result<(), Box<dyn std::error::Error>> {
    let root = PathBuf::from(std::env::var_os("LOCALAPPDATA").ok_or("missing local storage")?);
    if !root.is_absolute() {
        return Err("invalid local storage".into());
    }
    let dir = root.join("ZecClient").join("Tor");
    let config =
        TorClientConfigBuilder::from_directories(dir.join("state"), dir.join("cache")).build()?;
    let runtime = Builder::new_multi_thread()
        .worker_threads(2)
        .enable_all()
        .build()?;
    let client = runtime.block_on(async {
        TorClient::builder()
            .config(config)
            .create_unbootstrapped_async()
            .await
    })?;
    let slots = Arc::new(Semaphore::new(4));
    let mut input = io::stdin().lock();
    let mut command = [0; 32];
    while input.read_exact(&mut command).is_ok() {
        let name = pipe_name(&command).ok_or("invalid request")?;
        let Ok(permit) = Arc::clone(&slots).try_acquire_owned() else {
            reject_busy(&name);
            continue;
        };
        let client = Arc::clone(&client);
        runtime.spawn(async move {
            let _permit = permit;
            let Ok(pipe) = ClientOptions::new().open(&name) else {
                return;
            };
            // Arti resolves the hostname inside Tor. TLS stays in the desktop client.
            let Some(stream) =
                connect_until_closed(&pipe, CONNECT_TIMEOUT, client.connect(MARKET)).await
            else {
                return;
            };
            let _ = relay_bounded(pipe, stream, STREAM_TIMEOUT).await;
        });
    }
    runtime.shutdown_timeout(Duration::from_secs(1));
    Ok(())
}

fn main() -> ExitCode {
    match std::env::args().skip(1).collect::<Vec<_>>().as_slice() {
        [arg] if arg == "--version" => {
            println!("zec-route {}", env!("CARGO_PKG_VERSION"));
            ExitCode::SUCCESS
        }
        [arg] if arg == "--market" => match serve() {
            Ok(()) => ExitCode::SUCCESS,
            Err(_) => ExitCode::FAILURE,
        },
        _ => ExitCode::from(2),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Instant;
    use tokio::io::{AsyncReadExt, duplex};
    use tokio::net::windows::named_pipe::ServerOptions;

    fn test_pipe_name(tag: &str) -> String {
        format!(r"\\.\pipe\zec-route-test-{}-{tag}", std::process::id())
    }

    #[test]
    fn pipe_names_are_local_and_fixed_length() {
        assert_eq!(
            pipe_name(b"0123456789abcdef0123456789abcdef").unwrap(),
            r"\\.\pipe\zec-market-0123456789abcdef0123456789abcdef"
        );
        for byte in [b'/', b'\\', b'.', b':', b'\n', 0, 255] {
            let mut name = [b'1'; 32];
            name[0] = byte;
            assert!(pipe_name(&name).is_none());
        }
    }

    #[test]
    fn connect_aborts_when_pipe_closes_early() {
        let rt = Builder::new_current_thread().enable_all().build().unwrap();
        rt.block_on(async {
            let name = test_pipe_name("abort");
            let server = ServerOptions::new()
                .first_pipe_instance(true)
                .create(&name)
                .unwrap();
            let client = ClientOptions::new().open(&name).unwrap();
            server.connect().await.unwrap();

            let dropper = tokio::spawn(async move {
                tokio::time::sleep(Duration::from_millis(50)).await;
                drop(server);
            });

            let started = Instant::now();
            let result: Option<()> =
                connect_until_closed(&client, Duration::from_secs(30), async {
                    tokio::time::sleep(Duration::from_secs(30)).await;
                    Ok::<(), ()>(())
                })
                .await;
            dropper.await.unwrap();

            assert!(result.is_none());
            assert!(started.elapsed() < Duration::from_secs(2));
        });
    }

    #[test]
    fn connect_succeeds_and_relay_times_out_on_stalled_stream() {
        let rt = Builder::new_current_thread().enable_all().build().unwrap();
        rt.block_on(async {
            let name = test_pipe_name("relay");
            let mut server = ServerOptions::new()
                .first_pipe_instance(true)
                .create(&name)
                .unwrap();
            let client = ClientOptions::new().open(&name).unwrap();
            server.connect().await.unwrap();

            let (stream_a, _stream_b) = duplex(64);
            let connected = connect_until_closed(&client, Duration::from_secs(5), async {
                tokio::time::sleep(Duration::from_millis(30)).await;
                Ok::<_, ()>(stream_a)
            })
            .await;
            let stream = connected.expect("connect should complete while pipe is open");

            let started = Instant::now();
            let relay = tokio::spawn(async move {
                relay_bounded(client, stream, Duration::from_millis(120)).await
            });
            let mut ready = [0u8; 1];
            server.read_exact(&mut ready).await.unwrap();
            assert_eq!(ready, [1]);

            let finished_in_time = relay.await.unwrap();
            assert!(!finished_in_time);
            assert!(started.elapsed() < Duration::from_secs(2));
        });
    }

    #[test]
    fn reject_busy_closes_waiting_pipe_without_ready_byte() {
        let rt = Builder::new_current_thread().enable_all().build().unwrap();
        rt.block_on(async {
            let name = test_pipe_name("busy");
            let mut server = ServerOptions::new()
                .first_pipe_instance(true)
                .create(&name)
                .unwrap();

            let name_clone = name.clone();
            let rejecter = std::thread::spawn(move || reject_busy(&name_clone));
            server.connect().await.unwrap();
            rejecter.join().unwrap();

            let mut ready = [0u8; 1];
            assert!(server.read_exact(&mut ready).await.is_err());
        });
    }
}
