use zigbee_host::install_code::aes_mmo_hash;
use zigbee_host::NetworkSettings;
use zigbee_primitives::{ExtPanId, Key};

const HIGHEST_PAN_ID: u16 = 0xFFF7;

pub fn settings(key: &str, channel: u8) -> Result<NetworkSettings, String> {
    if key.len() != 32 || !key.bytes().all(|byte| byte.is_ascii_hexdigit()) {
        return Err("The network key is not 32 hexadecimal characters.".into());
    }
    if !(11..=26).contains(&channel) {
        return Err(format!(
            "Zigbee channel {channel} is not between 11 and 26."
        ));
    }
    let network_key: Key = key.parse().map_err(|_| "The network key cannot be read.")?;
    if network_key == Key::ZIGBEE_ALLIANCE_09
        || network_key.0.iter().all(|byte| *byte == network_key.0[0])
    {
        return Err("The network key is a well-known or trivial value. Use 32 random hexadecimal characters.".into());
    }

    let mut seed = b"reeve zigbee network identity".to_vec();
    seed.extend_from_slice(&network_key.0);
    let digest = aes_mmo_hash(&seed);
    let pan_id = u16::from_le_bytes([digest[0], digest[1]]) % HIGHEST_PAN_ID + 1;
    let mut identity = [0u8; 8];
    identity.copy_from_slice(&digest[2..10]);
    let extended_pan_id = ExtPanId((u64::from_le_bytes(identity) & 0x7FFF_FFFF_FFFF_FFFF) | 1);
    Ok(NetworkSettings {
        channel,
        pan_id,
        extended_pan_id,
        network_key,
        tx_power: None,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    const KEY: &str = "00112233445566778899aabbccddeeff";

    #[test]
    fn the_same_key_always_names_the_same_network() {
        assert_eq!(settings(KEY, 15), settings(&KEY.to_uppercase(), 15));
    }

    #[test]
    fn different_keys_name_different_networks() {
        let one = settings(KEY, 15).unwrap();
        let other = settings("ff112233445566778899aabbccddee00", 15).unwrap();
        assert_ne!(one.extended_pan_id, other.extended_pan_id);
    }

    #[test]
    fn no_key_leads_to_a_reserved_pan_id() {
        for number in 1..=70_000u32 {
            let key = format!("{number:032x}");
            assert!((1..=0xFFF7).contains(&settings(&key, 15).unwrap().pan_id));
        }
    }

    #[test]
    fn keys_everybody_knows_are_refused() {
        assert!(settings("5a6967426565416c6c69616e63653039", 15).is_err());
        assert!(settings("00000000000000000000000000000000", 15).is_err());
        assert!(settings("0011", 15).is_err());
    }

    #[test]
    fn a_channel_outside_the_band_is_refused() {
        assert!(settings(KEY, 10).is_err());
        assert!(settings(KEY, 27).is_err());
    }
}
