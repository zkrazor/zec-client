use arti_client::{TorClient, config::TorClientConfigBuilder};
use std::io::{self, Read};
use std::path::PathBuf;
use std::process::ExitCode;
use std::sync::Arc;
use std::time::Duration;
use tokio::io::{AsyncWriteExt, copy_bidirectional};
use tokio::net::windows::named_pipe::ClientOptions;
use tokio::runtime::Builder;
use tokio::sync::Semaphore;
use tokio::time::timeout;

const MARKET: (&str, u16) = ("api.exchange.coinbase.com", 443);

// Input is a fixed-size pipe suffix. There is no host, port or URL argument.
fn pipe_name(input: &[u8; 32]) -> Option<String> {
    if !input.iter().all(u8::is_ascii_hexdigit) {
        return None;
    }
    let name = std::str::from_utf8(input).ok()?;
    Some(format!(r"\\.\pipe\zec-market-{name}"))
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
        let client = Arc::clone(&client);
        let permit = Arc::clone(&slots).try_acquire_owned()?;
        runtime.spawn(async move {
            let _permit = permit;
            let Ok(mut pipe) = ClientOptions::new().open(name) else {
                return;
            };
            // Arti resolves the hostname inside Tor. TLS stays in the desktop client.
            let Ok(Ok(mut stream)) = timeout(Duration::from_secs(60), client.connect(MARKET)).await
            else {
                return;
            };
            if pipe.write_all(&[1]).await.is_ok() {
                let _ = copy_bidirectional(&mut pipe, &mut stream).await;
            }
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
}
