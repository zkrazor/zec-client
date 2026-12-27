mod common;

#[cfg(windows)]
#[tokio::test(flavor = "current_thread")]
async fn reopen_wallet_in_long_windows_directory() {
    let tmp = tempfile::tempdir().unwrap();
    let stage = tmp.path().join("stage");
    std::fs::create_dir(&stage).unwrap();
    let (before, _, _) = common::fixture();
    let mut ledger = Ledger::initialize(&stage, &SecretVec::new(vec![17; 32]), &before).unwrap();
    let address = ledger.snapshot().unwrap().address;
    drop(ledger);

    // Use ordinary directory components. Only the complete path exceeds MAX_PATH.
    let root = tmp.path().join("a".repeat(132)).join("b".repeat(132));
    std::fs::create_dir_all(&root).unwrap();
    std::fs::rename(stage, root.join("profile-local")).unwrap();
    for _ in 0..2 {
        let status = zec_testnet::execute(&root, br#"{"op":"status","profile":"local"}"#)
            .await
            .unwrap();
        assert_eq!(status["wallet"]["address"], address);
        assert_eq!(status["wallet"]["total"], 0);
        assert!(status["payment"].is_null());
    }
    tmp.close().unwrap();
}

#[test]
fn failed_checkpoint_write_rolls_back_entire_scan() {
    let folder = tempfile::tempdir().unwrap();
    let (before, batch, end) = common::fixture();
    let mut ledger = zec_testnet::ledger::Ledger::initialize(
        folder.path(),
        &secrecy::SecretVec::new(vec![17; 32]),
        &before,
    )
    .unwrap();
    let saved = ledger.snapshot().unwrap();
    let db = rusqlite::Connection::open(folder.path().join("view.sqlite3")).unwrap();
    db.execute_batch("CREATE TRIGGER no_write BEFORE INSERT ON ext_sync BEGIN SELECT RAISE(ABORT,'injected'); END;").unwrap();
    let tip = end.height as u32;
    assert!(
        ledger
            .apply(&batch, end.clone(), tip, "local", None)
            .is_err()
    );
    drop(ledger);
    let mut reopened = zec_testnet::ledger::Ledger::open(folder.path()).unwrap();
    let same = reopened.snapshot().unwrap();
    assert_eq!(
        (saved.scanned, saved.tip, saved.total),
        (same.scanned, same.tip, same.total)
    );
    db.execute_batch("DROP TRIGGER no_write").unwrap();
    reopened.apply(&batch, end, tip, "local", None).unwrap();
    assert_eq!(reopened.snapshot().unwrap().scanned, Some(tip));
}
use secrecy::SecretVec;
use zec_testnet::{batch::state, ledger::Ledger, source::check_tip};

#[test]
fn real_blocks_survive_restart_and_repair() {
    let folder = tempfile::tempdir().unwrap();
    let (before, batch, end) = common::fixture();
    let tip = end.height as u32;
    let mut ledger =
        Ledger::initialize(folder.path(), &SecretVec::new(vec![17; 32]), &before).unwrap();
    let address = ledger.snapshot().unwrap().address;
    assert!(address.starts_with("utest1"));
    batch
        .verify(&state(&before).unwrap(), &state(&end).unwrap())
        .unwrap();
    ledger
        .apply(&batch, end.clone(), tip, "local", None)
        .unwrap();
    assert!(
        ledger
            .apply(&batch, end.clone(), tip, "other", None)
            .is_err()
    );
    drop(ledger);
    let mut ledger = Ledger::open(folder.path()).unwrap();
    let data = ledger.snapshot().unwrap();
    assert_eq!(data.address, address);
    assert_eq!(data.scanned, Some(tip));
    assert_eq!(data.tip, Some(tip));
    assert_eq!(data.total, 0);
    assert_eq!(data.last_source, "local");
    ledger
        .apply(&batch, end.clone(), tip, "second", Some(&before))
        .unwrap();
    assert_eq!(ledger.snapshot().unwrap().last_source, "second");
    assert_eq!(ledger.snapshot().unwrap().address, address);
}

// Exercise a profile created before write-ahead logging was enabled.
#[cfg(windows)]
#[test]
fn rollback_profile_reopens_and_survives_a_concurrent_reader() {
    use rusqlite::Connection;
    let folder = tempfile::tempdir().unwrap();
    let (before, batch, end) = common::fixture();
    let tip = end.height as u32;
    let seed = SecretVec::new(vec![17; 32]);
    let mut ledger = Ledger::initialize(folder.path(), &seed, &before).unwrap();
    let original = ledger.snapshot().unwrap().address;
    drop(ledger);
    let file = folder.path().join("view.sqlite3");
    let conn = Connection::open(&file).unwrap();
    let mode: String = conn
        .query_row("PRAGMA journal_mode=DELETE", [], |r| r.get(0))
        .unwrap();
    assert_eq!(mode, "delete");
    drop(conn);

    let mut ledger = Ledger::open(folder.path()).unwrap();
    assert_eq!(ledger.snapshot().unwrap().address, original);
    let reader = Connection::open(&file).unwrap();
    let mode: String = reader
        .query_row("PRAGMA journal_mode", [], |r| r.get(0))
        .unwrap();
    let windows = std::path::PathBuf::from(std::env::var_os("SystemRoot").unwrap());
    let real = folder.path().canonicalize().unwrap();
    let system = windows.canonicalize().unwrap();
    if real.components().next() == system.components().next() {
        assert_eq!(mode, "wal");
    }
    let saved_height = || {
        reader
            .query_row("SELECT MAX(height) FROM ext_sync", [], |r| {
                r.get::<_, u64>(0)
            })
            .unwrap()
    };
    if mode == "wal" {
        reader.execute_batch("BEGIN").unwrap();
        assert_eq!(saved_height(), before.height);
    }
    ledger.apply(&batch, end, tip, "offline", None).unwrap();
    if mode == "wal" {
        assert_eq!(saved_height(), before.height);
        reader.execute_batch("COMMIT").unwrap();
    }
    assert_eq!(saved_height(), u64::from(tip));
    drop(reader);
    drop(ledger);
    let data = Ledger::open(folder.path()).unwrap().snapshot().unwrap();
    assert_eq!(data.address, original);
    assert_eq!(data.scanned, Some(tip));
    assert_eq!(data.last_source, "offline");
}

#[test]
fn malformed_chain_data_is_rejected() {
    let (before, mut blocks, after) = common::fixture();
    let prior = state(&before).unwrap();
    let end = state(&after).unwrap();
    blocks.0[10].prev_hash[0] ^= 1;
    assert!(blocks.verify(&prior, &end).is_err());
    blocks.0[10].prev_hash[0] ^= 1;
    blocks.0[9]
        .chain_metadata
        .as_mut()
        .unwrap()
        .ironwood_commitment_tree_size += 1;
    assert!(blocks.verify(&prior, &end).is_err());
    blocks.0[9]
        .chain_metadata
        .as_mut()
        .unwrap()
        .ironwood_commitment_tree_size -= 1;
    blocks.0[20].height += 1;
    assert!(blocks.verify(&prior, &end).is_err());
    blocks.0[20].height -= 1;
    blocks.0.pop();
    assert!(blocks.verify(&prior, &end).is_err());
    let mut wrong = before;
    wrong.network = "main".into();
    assert!(state(&wrong).is_err());
}

#[test]
fn reject_wrong_branch_and_chain() {
    let mut info = zcash_client_backend::proto::service::LightdInfo {
        chain_name: "test".into(),
        sapling_activation_height: 280000,
        block_height: 4781052,
        consensus_branch_id: "42e13092".into(),
        ..Default::default()
    };
    assert_eq!(check_tip(&info), Ok(4781052));
    info.chain_name = "main".into();
    assert!(check_tip(&info).is_err());
    info.chain_name = "test".into();
    info.consensus_branch_id = "00000000".into();
    assert!(check_tip(&info).is_err());
}

#[test]
fn inflated_reported_tip_does_not_brick_wallet() {
    let folder = tempfile::tempdir().unwrap();
    let (before, batch, end) = common::fixture();
    let scanned_tip = end.height as u32;
    let inflated_tip = u32::MAX - 1;
    let mut ledger =
        Ledger::initialize(folder.path(), &SecretVec::new(vec![17; 32]), &before).unwrap();

    // First sync advertises an inflated unverified tip while serving valid blocks up to scanned_tip.
    ledger
        .apply(&batch, end.clone(), inflated_tip, "dishonest", None)
        .unwrap();
    let mid = ledger.snapshot().unwrap();
    assert_eq!(mid.scanned, Some(scanned_tip));
    assert_eq!(mid.tip, Some(inflated_tip));
    assert_eq!(mid.spendable, 0);
    drop(ledger);

    // Reopening preserves the incomplete state until an honest source is contacted,
    // without locking db.chain_height() to the unverified height.
    let mut reopened = Ledger::open(folder.path()).unwrap();
    let after_open = reopened.snapshot().unwrap();
    assert_eq!(after_open.scanned, Some(scanned_tip));
    assert_eq!(after_open.tip, Some(inflated_tip));
    assert_eq!(after_open.spendable, 0);

    // Switching back to an honest server at scanned_tip succeeds and restores tip == scanned.
    reopened
        .apply(&batch, end, scanned_tip, "honest", Some(&before))
        .unwrap();
    let recovered = reopened.snapshot().unwrap();
    assert_eq!(recovered.scanned, Some(scanned_tip));
    assert_eq!(recovered.tip, Some(scanned_tip));
    assert_eq!(recovered.last_source, "honest");
}
