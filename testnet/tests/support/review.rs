//! Only called with disposable keys from the offline ledger tests.
use super::Plan;
use orchard::keys::{FullViewingKey, Scope, SpendingKey};
use pczt::roles::verifier::{OrchardError, Verifier};
use serde_json::json;
use std::{fs::File, path::PathBuf};
use zcash_keys::address::UnifiedAddress;
use zcash_protocol::consensus::BlockHeight;
use zec_client_sdk::{Network, Pczt, Refusal, chain};

fn replace_once(haystack: &[u8], needle: &[u8], replacement: &[u8]) -> Vec<u8> {
    let mut matches = haystack
        .windows(needle.len())
        .enumerate()
        .filter_map(|(i, w)| (w == needle).then_some(i));
    let pos = matches.next().expect("needle present in serialized PCZT");
    assert!(matches.next().is_none(), "needle unique in serialized PCZT");
    let mut out = Vec::with_capacity(haystack.len() - needle.len() + replacement.len());
    out.extend_from_slice(&haystack[..pos]);
    out.extend_from_slice(replacement);
    out.extend_from_slice(&haystack[pos + needle.len()..]);
    out
}

impl Plan {
    pub(crate) fn check_two_inputs(&self) {
        let mut expected = self.expected();
        let full = expected.review(&self.pczt).unwrap();
        assert_eq!((full.inputs, full.change), (2, 498_000));
        for note in &self.nullifiers {
            expected.nullifiers = std::slice::from_ref(note);
            assert_eq!(expected.review(&self.pczt), Err(Refusal::WrongInput));
        }
    }

    pub(crate) fn check_sdk(&self, mut alternate: Plan) {
        let expected = self.expected();
        let bytes = self.pczt.clone().serialize().unwrap();
        let proposal = Pczt::parse(&bytes).unwrap();
        let receipt = self.review().unwrap();
        assert_eq!(expected.review(&proposal).unwrap(), receipt);
        assert_eq!(receipt.txid, proposal.txid().unwrap().to_string());
        assert_eq!(receipt.amount, 2_000_000);
        assert_eq!((receipt.fee, receipt.change), (2_000, 2_998_000));

        let other = alternate.pczt.clone().serialize().unwrap();
        assert_eq!(expected.review(&alternate.pczt), Err(Refusal::Amount));
        alternate.intent = self.intent;
        assert!(alternate.review().is_err());

        // Forging unauthenticated output.recipient metadata to match a victim's expected
        // payee while cmx/cv_net/enc_ciphertext still commit to another address must fail.
        let victim_sk = SpendingKey::from_bytes([19; 32]).unwrap();
        let victim_orchard = FullViewingKey::from(&victim_sk).address_at(0u32, Scope::External);
        let victim_raw = victim_orchard.to_raw_address_bytes();
        let victim_addr =
            UnifiedAddress::from_receivers(Some(victim_orchard), None, None, None, None)
                .unwrap()
                .encode(&self.network);
        let forged_bytes = replace_once(&bytes, &self.intent.request.payee, &victim_raw);
        let forged = Pczt::parse(&forged_bytes).unwrap();
        let mut forged_expected = expected;
        forged_expected.recipient = &victim_addr;
        forged_expected.intent.request.payee = victim_raw;
        assert_eq!(
            forged_expected.review(&forged),
            Err(Refusal::InvalidProposal)
        );

        // Tampering with committed ciphertext, ephemeral key, cmx, cv_net, bsk, or zkproof
        // must fail review even when plaintext metadata still matches expected intent.
        let mut enc_ciphertext = [0u8; 580];
        let mut cv_nets = [[0u8; 32]; 2];
        Verifier::new(proposal.clone())
            .unwrap()
            .with_ironwood::<(), _>(|bundle| {
                enc_ciphertext = bundle.actions()[0]
                    .output()
                    .encrypted_note()
                    .enc_ciphertext
                    .0;
                cv_nets[0] = bundle.actions()[0].cv_net().to_bytes();
                cv_nets[1] = bundle.actions()[1].cv_net().to_bytes();
                Ok(())
            })
            .map_err(|_: OrchardError<()>| ())
            .unwrap();
        assert_eq!(&bytes[bytes.len() - 34..bytes.len() - 32], &[0x00, 0x01]);
        let bsk_bytes: [u8; 32] = bytes[bytes.len() - 32..].try_into().unwrap();

        let mut bad_ct = enc_ciphertext;
        bad_ct[60] ^= 1;
        let tampered_ct = Pczt::parse(&replace_once(&bytes, &enc_ciphertext, &bad_ct)).unwrap();
        assert_eq!(expected.review(&tampered_ct), Err(Refusal::InvalidProposal));

        let epk = *proposal.ironwood().actions()[0].output().ephemeral_key();
        let mut bad_epk = epk;
        bad_epk[0] ^= 1;
        let tampered_epk = Pczt::parse(&replace_once(&bytes, &epk, &bad_epk)).unwrap();
        assert_eq!(
            expected.review(&tampered_epk),
            Err(Refusal::InvalidProposal)
        );

        let cmx = proposal.ironwood().actions()[0].output().cmx().unwrap();
        let mut bad_cmx = cmx;
        bad_cmx[0] ^= 1;
        let tampered_cmx = Pczt::parse(&replace_once(&bytes, &cmx, &bad_cmx)).unwrap();
        assert_eq!(
            expected.review(&tampered_cmx),
            Err(Refusal::InvalidProposal)
        );

        // Swap cv_net between the two actions (both valid curve points, wrong per-action values).
        let swapped_cv = {
            let tmp = [0xAA; 32];
            let s1 = replace_once(&bytes, &cv_nets[0], &tmp);
            let s2 = replace_once(&s1, &cv_nets[1], &cv_nets[0]);
            replace_once(&s2, &tmp, &cv_nets[1])
        };
        let tampered_cv = Pczt::parse(&swapped_cv).unwrap();
        assert_eq!(expected.review(&tampered_cv), Err(Refusal::InvalidProposal));

        // Attaching a pre-built zkproof (None -> Some([0x42])) before review must fail.
        let mut tail_none = vec![0x00, 0x01];
        tail_none.extend_from_slice(&bsk_bytes);
        let mut tail_proved = vec![0x01, 0x01, 0x42, 0x01];
        tail_proved.extend_from_slice(&bsk_bytes);
        let pre_proved = Pczt::parse(&replace_once(&bytes, &tail_none, &tail_proved)).unwrap();
        assert_eq!(expected.review(&pre_proved), Err(Refusal::InvalidProposal));

        // Corrupting bsk (when still a valid scalar) must fail bvk/bsk consistency.
        let mut bad_bsk = bsk_bytes;
        bad_bsk[0] ^= 1;
        if let Ok(tampered_bsk) = Pczt::parse(&replace_once(&bytes, &bsk_bytes, &bad_bsk)) {
            assert_eq!(
                expected.review(&tampered_bsk),
                Err(Refusal::InvalidProposal)
            );
        }

        // Spend funds mismatch must be rejected even if outputs were otherwise consistent.
        let mut bad_funds = expected;
        bad_funds.intent.funds += 1;
        assert_eq!(bad_funds.review(&proposal), Err(Refusal::Funding));

        // ZIP 316 R2 unified addresses with expiry metadata must be rejected.
        let payee_orchard = zec_client_sdk::receiver(self.network, &self.recipient).unwrap();
        let expiring_height = UnifiedAddress::from_receivers(
            Some(payee_orchard),
            None,
            None,
            Some(BlockHeight::from_u32(expected.target + 10)),
            None,
        )
        .unwrap()
        .encode(&self.network);
        let mut bad_r1 = expected;
        bad_r1.recipient = &expiring_height;
        assert_eq!(bad_r1.review(&proposal), Err(Refusal::Receiver));

        let expiring_time = UnifiedAddress::from_receivers(
            Some(payee_orchard),
            None,
            None,
            None,
            Some(1_800_000_000),
        )
        .unwrap()
        .encode(&self.network);
        bad_r1.recipient = &expiring_time;
        assert_eq!(bad_r1.review(&proposal), Err(Refusal::Receiver));

        let mut bad = expected;
        bad.network = match expected.network {
            Network::MainNetwork => Network::TestNetwork,
            Network::TestNetwork => Network::MainNetwork,
        };
        assert_eq!(bad.review(&proposal), Err(Refusal::Network));
        let mut bad = expected;
        bad.target = u32::MAX;
        assert!(bad.review(&proposal).is_err());
        let mut bad = expected;
        bad.target += 1;
        assert_eq!(bad.review(&proposal), Err(Refusal::Expired));
        let mut bad = expected;
        bad.anchor[0] ^= 1;
        assert_eq!(bad.review(&proposal), Err(Refusal::WrongInput));
        let mut bad = expected;
        let duplicate = [expected.nullifiers[0]; 2];
        bad.nullifiers = &duplicate;
        assert_eq!(bad.review(&proposal), Err(Refusal::WrongInput));
        bad.nullifiers = &[];
        assert_eq!(bad.review(&proposal), Err(Refusal::WrongInput));
        // The IO finalizer signs padding before review. It cannot stand in for a selected note.
        let actions = proposal.ironwood().actions();
        assert_eq!(expected.nullifiers.len(), 1);
        let padding = actions
            .iter()
            .find(|a| a.spend().spend_auth_sig().is_some())
            .unwrap();
        let filler = *padding.spend().nullifier();
        assert_ne!(filler, expected.nullifiers[0]);
        let only_padding = [filler];
        bad.nullifiers = &only_padding;
        assert_eq!(bad.review(&proposal), Err(Refusal::WrongInput));
        let with_padding = [expected.nullifiers[0], filler];
        bad.nullifiers = &with_padding;
        assert_eq!(bad.review(&proposal), Err(Refusal::WrongInput));
        let mut bad = expected;
        bad.fee += 1;
        assert_eq!(bad.review(&proposal), Err(Refusal::Fee));
        let mut bad = expected;
        bad.intent.own_change[0] ^= 1;
        assert_eq!(bad.review(&proposal), Err(Refusal::Change));
        let mut bad = expected;
        bad.intent.request.payee[0] ^= 1;
        assert_eq!(bad.review(&proposal), Err(Refusal::Receiver));

        // The gate separately compiles an external consumer and compares its
        // results with the real wallet. No proposal is exported in normal use.
        if let Some(dir) = std::env::var_os("ZEC_REVIEW_CASES") {
            let filename = PathBuf::from(dir).join(format!("{}.json", chain(self.network)));
            let file = File::create_new(filename).unwrap();
            let case = json!({
                "expected": receipt, "other": hex::encode(other), "padding": filler,
                "input": {
                    "network": chain(self.network), "target": expected.target,
                    "recipient": self.recipient, "payee": hex::encode(self.intent.request.payee),
                    "amount": self.intent.request.amount, "funds": self.intent.funds,
                    "change_receiver": hex::encode(self.intent.own_change),
                    "fee": self.fee, "max_fee": self.intent.max_fee,
                    "anchor": expected.anchor, "nullifiers": self.nullifiers, "pczt": hex::encode(bytes)
                }
            });
            serde_json::to_writer(file, &case).unwrap();
        }
    }
}
