pub const FORWARDED: [u16; 1] = [0xEF00];

const CLUSTER_SPECIFIC: u8 = 0x01;
const FRAME_TYPE: u8 = 0x03;
const VENDOR_SPECIFIC: u8 = 0x04;
const NO_DEFAULT_RESPONSE: u8 = 0x10;
const REPLACED_BY_THE_HOST: u8 = 0;

pub fn cluster_command(frame: &[u8]) -> Option<(u8, &[u8])> {
    match frame {
        [control, _, command, payload @ ..]
            if control & (FRAME_TYPE | VENDOR_SPECIFIC) == CLUSTER_SPECIFIC =>
        {
            Some((*command, payload))
        }
        _ => None,
    }
}

pub fn to_server(command: u8, payload: &[u8]) -> Vec<u8> {
    let mut frame = vec![
        CLUSTER_SPECIFIC | NO_DEFAULT_RESPONSE,
        REPLACED_BY_THE_HOST,
        command,
    ];
    frame.extend_from_slice(payload);
    frame
}

pub fn to_hex(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

pub fn from_hex(text: &str) -> Option<Vec<u8>> {
    if !text.is_ascii() || !text.len().is_multiple_of(2) {
        return None;
    }
    (0..text.len())
        .step_by(2)
        .map(|at| u8::from_str_radix(&text[at..at + 2], 16).ok())
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_frame_survives_the_way_to_the_adapter_and_back() {
        let payload = from_hex("0001020200040000009b").unwrap();
        assert_eq!(to_hex(&payload), "0001020200040000009b");
        assert_eq!(
            cluster_command(&to_server(2, &payload)),
            Some((2, payload.as_slice()))
        );
    }

    #[test]
    fn only_commands_of_the_cluster_itself_are_passed_on() {
        assert_eq!(cluster_command(&[0x18, 1, 0x0A, 0, 0]), None);
        assert_eq!(cluster_command(&[0x1D, 0x41, 0x10, 1, 2]), None);
        assert_eq!(cluster_command(&[0x09, 1]), None);
    }

    #[test]
    fn text_that_is_not_hexadecimal_is_refused() {
        assert_eq!(from_hex("0"), None);
        assert_eq!(from_hex("zz"), None);
    }
}
