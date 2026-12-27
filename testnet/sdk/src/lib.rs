//! Offline review of a Zcash V7 payment. Supply trusted intent and chain context
//! independently of the proposal. Signing, proof verification and consensus
//! validation remain the responsibility of the wallet and node.
#[cfg(feature = "json")]
pub mod json;

use orchard::{
    Note,
    bundle::BundleVersion,
    note::{ExtractedNoteCommitment, NoteVersion, Rho},
    note_encryption::{IronwoodDomain, IronwoodNoteEncryption},
    primitives::redpallas,
    value::ValueCommitment,
};
pub use pczt::Pczt;
use pczt::roles::verifier::{OrchardError, Verifier};
use serde::{Deserialize, Serialize};
use zcash_address::unified::Typecode;
use zcash_keys::address::UnifiedAddress;
use zcash_note_encryption::Domain;
use zcash_primitives::transaction::{EffectsOnly, TransactionData, TxVersion, txid::to_txid};
pub use zcash_protocol::consensus::Network;
use zcash_protocol::{
    consensus::{BranchId, NetworkConstants, Parameters, default_tx_expiry_delta},
    constants::V7_VERSION_GROUP_ID,
    memo::MemoBytes,
    value::ZatBalance,
};
pub use zec_core::review::{Intent, Output, Refusal, Request};

/// Maximum fee in zatoshis, even if the caller supplies a higher limit.
pub const MAX_FEE: u64 = 2000;

/// Local checkout context. The merchant deadline is distinct from chain expiry.
/// This data is never included in the transaction or its memo.
#[derive(Clone, Copy, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Purchase {
    pub item: u32,
    pub listing: u64,
    pub expires: u64,
}

/// Payment details for display. An approval must still bind all these fields.
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Review {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub purchase: Option<Purchase>,
    pub network: String,
    pub txid: String,
    pub recipient: String,
    pub amount: u64,
    pub fee: u64,
    pub change: u64,
    pub target: u32,
    pub expiry: u32,
    pub inputs: usize,
}

pub fn chain(network: Network) -> &'static str {
    match network {
        Network::MainNetwork => "main",
        Network::TestNetwork => "test",
    }
}

/// Decode only a canonical Orchard-only unified address on the selected network.
pub fn receiver(net: Network, recipient: &str) -> Result<orchard::Address, &'static str> {
    if recipient.len() > 512 {
        return Err("invalid address");
    }
    let ua =
        UnifiedAddress::decode(&net, recipient).map_err(|_| "invalid address for this network")?;
    if ua.has_transparent()
        || ua.has_sapling()
        || !ua.unknown().is_empty()
        || ua.expiry_height().is_some()
        || ua.expiry_time().is_some()
    {
        return Err("use a canonical Orchard-only unified address");
    }
    let pruned = ua
        .prune_retaining(&[Typecode::ORCHARD])
        .map_err(|_| "use a canonical Orchard-only unified address")?
        .ok_or("no shielded receiver")?;
    if pruned.encode(&net) != recipient {
        return Err("use a canonical Orchard-only unified address");
    }
    pruned.orchard().copied().ok_or("no shielded receiver")
}

/// Trusted context for one proposal. Amounts are integer zatoshis. The wallet
/// supplies its change receiver, selected note nullifiers, total and anchor.
#[derive(Clone, Copy)]
pub struct Expected<'a> {
    pub network: Network,
    pub target: u32,
    pub recipient: &'a str,
    pub intent: Intent,
    pub fee: u64,
    pub anchor: [u8; 32],
    pub nullifiers: &'a [[u8; 32]],
}

impl Expected<'_> {
    /// Check an unsigned proposal against the caller's intent. No wallet files,
    /// network access, signing keys, proof generation or side effects are needed.
    pub fn review(&self, proposal: &Pczt) -> Result<Review, Refusal> {
        let meta = proposal.global();
        let branch = BranchId::for_height(&self.network, self.target.into());
        if branch != BranchId::Nu8
            || *meta.consensus_branch_id() != u32::from(branch)
            || *meta.coin_type() != self.network.network_type().coin_type()
        {
            return Err(Refusal::Network);
        }
        if *meta.tx_version() != 7
            || *meta.version_group_id() != V7_VERSION_GROUP_ID
            || *meta.tx_modifiable() != 0
            || meta.fallback_lock_time().is_some_and(|t| t != 0)
        {
            return Err(Refusal::InvalidProposal);
        }
        let expiry = *meta.expiry_height();
        if self.target.checked_add(default_tx_expiry_delta(branch)) != Some(expiry) {
            return Err(Refusal::Expired);
        }
        let t = proposal.transparent();
        let pool = proposal.ironwood();
        if meta.zip233_amount().into_u64() != 0
            || !(t.inputs().is_empty()
                && t.outputs().is_empty()
                && t.pq_inputs().is_empty()
                && t.pq_outputs().is_empty()
                && proposal.sapling().outputs().is_empty()
                && proposal.sapling().spends().is_empty()
                && *proposal.sapling().value_sum() == 0
                && proposal.orchard().actions().is_empty()
                && *proposal.orchard().value_sum() == (0, false)
                && proposal.orchard().zkproof().is_none())
            || pool.actions().len() != 2
        {
            return Err(Refusal::ExtraEffect);
        }
        if *pool.anchor() != Some(self.anchor)
            || !matches!(self.nullifiers, [_] | [_, _])
            || matches!(self.nullifiers, [a, b] if a == b)
        {
            return Err(Refusal::WrongInput);
        }
        for nf in self.nullifiers {
            if pool
                .actions()
                .iter()
                .filter(|a| a.spend().nullifier() == nf)
                .count()
                != 1
            {
                return Err(Refusal::WrongInput);
            }
        }
        let fee_zats = meta.fee().ok_or(Refusal::InvalidProposal)?;
        let fee = fee_zats.into_u64();
        // A single shielded pool funds both outputs and the entire fee.
        if self.fee != fee || fee > MAX_FEE || *pool.value_sum() != (fee, false) {
            return Err(Refusal::Fee);
        }
        let payee = receiver(self.network, self.recipient).map_err(|_| Refusal::Receiver)?;
        if payee.to_raw_address_bytes() != self.intent.request.payee {
            return Err(Refusal::Receiver);
        }
        let mut outputs = [Output {
            receiver: [0; 43],
            value: 0,
        }; 2];
        let mut txid = None;
        let verifier = Verifier::new(proposal.clone()).map_err(|_| Refusal::InvalidProposal)?;
        verifier
            .with_ironwood(|bundle| {
                if bundle.zkproof().is_some()
                    || *bundle.bundle_version() != BundleVersion::ironwood_v3()
                    || *bundle.flags() != BundleVersion::ironwood_v3().default_flags()
                {
                    return Err(OrchardError::Custom(Refusal::InvalidProposal));
                }
                if bundle.anchor().map(|a| a.to_bytes()) != Some(self.anchor) {
                    return Err(OrchardError::Custom(Refusal::WrongInput));
                }
                let bsk = bundle
                    .bsk()
                    .as_ref()
                    .ok_or(OrchardError::Custom(Refusal::InvalidProposal))?;
                let bvk_expected = (bundle
                    .actions()
                    .iter()
                    .map(|a| a.cv_net())
                    .sum::<ValueCommitment>()
                    - ValueCommitment::derive_public(*bundle.value_sum()))
                .to_bytes();
                let bvk_from_bsk: [u8; 32] = (&redpallas::VerificationKey::from(bsk)).into();
                if bvk_from_bsk != bvk_expected {
                    return Err(OrchardError::Custom(Refusal::InvalidProposal));
                }
                let mut spend_total: u64 = 0;
                for (dst, action) in outputs.iter_mut().zip(bundle.actions()) {
                    let spend = action.spend();
                    if spend.dummy_sk().is_some() {
                        return Err(OrchardError::Custom(Refusal::InvalidProposal));
                    }
                    // IO finalization signs padding. Exactly the wallet's chosen notes
                    // must still require signatures at the unsigned review boundary.
                    let selected = self.nullifiers.contains(&spend.nullifier().to_bytes());
                    if selected == spend.spend_auth_sig().is_some() {
                        return Err(OrchardError::Custom(Refusal::WrongInput));
                    }
                    let spend_value = spend
                        .value()
                        .ok_or(OrchardError::Custom(Refusal::WrongInput))?
                        .inner();
                    if !selected {
                        if spend_value != 0 {
                            return Err(OrchardError::Custom(Refusal::WrongInput));
                        }
                    } else {
                        spend_total = spend_total
                            .checked_add(spend_value)
                            .ok_or(OrchardError::Custom(Refusal::Funding))?;
                    }
                    let o = action.output();
                    let recipient = o
                        .recipient()
                        .ok_or(OrchardError::Custom(Refusal::InvalidProposal))?;
                    let value = o
                        .value()
                        .ok_or(OrchardError::Custom(Refusal::InvalidProposal))?;
                    let rseed = o
                        .rseed()
                        .ok_or(OrchardError::Custom(Refusal::InvalidProposal))?;
                    if let Some(addr) = o.user_address()
                        && receiver(self.network, addr).ok() != Some(recipient)
                    {
                        return Err(OrchardError::Custom(Refusal::Receiver));
                    }
                    action
                        .verify_cv_net()
                        .map_err(|_| OrchardError::Custom(Refusal::InvalidProposal))?;
                    let rho = Rho::from_bytes(&spend.nullifier().to_bytes())
                        .into_option()
                        .ok_or(OrchardError::Custom(Refusal::InvalidProposal))?;
                    let note = Note::from_parts(recipient, value, rho, rseed, NoteVersion::V3)
                        .into_option()
                        .ok_or(OrchardError::Custom(Refusal::InvalidProposal))?;
                    if ExtractedNoteCommitment::from(note.commitment()) != *o.cmx() {
                        return Err(OrchardError::Custom(Refusal::InvalidProposal));
                    }
                    let enc =
                        IronwoodNoteEncryption::new(None, note, MemoBytes::empty().into_bytes());
                    let encrypted = o.encrypted_note();
                    if IronwoodDomain::epk_bytes(enc.epk()).0 != encrypted.epk_bytes
                        || enc.encrypt_note_plaintext().0 != encrypted.enc_ciphertext.0
                    {
                        return Err(OrchardError::Custom(Refusal::InvalidProposal));
                    }
                    dst.receiver = recipient.to_raw_address_bytes();
                    dst.value = value.inner();
                }
                if spend_total != self.intent.funds {
                    return Err(OrchardError::Custom(Refusal::Funding));
                }
                let ironwood = bundle
                    .extract_effects::<ZatBalance>()
                    .map_err(|_| OrchardError::Custom(Refusal::InvalidProposal))?
                    .map(|b| {
                        b.map_authorization_with_anchor(
                            &mut (),
                            |_, _| None,
                            |_, _, sig| sig,
                            |_, auth| auth,
                        )
                    });
                let tx_data = TransactionData::<EffectsOnly>::from_parts_v7(
                    branch,
                    0,
                    expiry.into(),
                    ZatBalance::zero(),
                    |_| None,
                    meta.zip233_amount(),
                    fee_zats,
                    None,
                    None,
                    None,
                    ironwood,
                )
                .map_err(|_| OrchardError::Custom(Refusal::InvalidProposal))?;
                let digests = tx_data
                    .txid_digests(&())
                    .map_err(|_| OrchardError::Custom(Refusal::InvalidProposal))?;
                txid = Some(
                    to_txid(TxVersion::V7, branch, &digests)
                        .ok_or(OrchardError::Custom(Refusal::InvalidProposal))?
                        .to_string(),
                );
                Ok(())
            })
            .map_err(|err| match err {
                OrchardError::Custom(reason) => reason,
                _ => Refusal::InvalidProposal,
            })?;
        let effects = self.intent.check(fee, &outputs)?;
        Ok(Review {
            purchase: None,
            network: chain(self.network).into(),
            txid: txid.ok_or(Refusal::InvalidProposal)?,
            recipient: self.recipient.into(),
            amount: effects.payment,
            change: effects.change,
            fee,
            target: self.target,
            expiry,
            inputs: self.nullifiers.len(),
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use orchard::keys::{FullViewingKey, Scope, SpendingKey};
    use zcash_address::unified::{Address, Encoding, MetadataItem, Receiver, Revision, Uitem};

    #[test]
    fn receiver_rejects_expiring_and_metadata_unified_addresses() {
        let sk = SpendingKey::from_bytes([7; 32]).unwrap();
        let orchard = FullViewingKey::from(&sk).address_at(0u32, Scope::External);
        let raw = orchard.to_raw_address_bytes();

        for net in [Network::MainNetwork, Network::TestNetwork] {
            let net_type = net.network_type();
            let canonical =
                Address::try_from_items(Revision::R0, vec![Uitem::Data(Receiver::Orchard(raw))])
                    .unwrap()
                    .encode(&net_type);
            assert_eq!(receiver(net, &canonical), Ok(orchard));

            let with_height = Address::try_from_items(
                Revision::R2,
                vec![
                    Uitem::Data(Receiver::Orchard(raw)),
                    Uitem::Metadata(MetadataItem::ExpiryHeight(4_800_000)),
                ],
            )
            .unwrap()
            .encode(&net_type);
            assert!(receiver(net, &with_height).is_err());

            let with_time = Address::try_from_items(
                Revision::R2,
                vec![
                    Uitem::Data(Receiver::Orchard(raw)),
                    Uitem::Metadata(MetadataItem::ExpiryTime(1_800_000_000)),
                ],
            )
            .unwrap()
            .encode(&net_type);
            assert!(receiver(net, &with_time).is_err());

            let r2_without_meta =
                Address::try_from_items(Revision::R2, vec![Uitem::Data(Receiver::Orchard(raw))])
                    .unwrap()
                    .encode(&net_type);
            assert_ne!(r2_without_meta, canonical);
            assert!(receiver(net, &r2_without_meta).is_err());

            let with_should_meta = Address::try_from_items(
                Revision::R2,
                vec![
                    Uitem::Data(Receiver::Orchard(raw)),
                    Uitem::Metadata(MetadataItem::Unknown {
                        typecode: 0xC0,
                        data: vec![1, 2],
                    }),
                ],
            )
            .unwrap()
            .encode(&net_type);
            assert!(receiver(net, &with_should_meta).is_err());
        }
    }
}
