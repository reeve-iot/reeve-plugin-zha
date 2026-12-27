use zigbee_host::NcpKind;
use zigbee_znp::ids::product::ZSTACK_3X0;

pub const SUPPORTED: &str =
    "Supported are Silicon Labs EmberZNet 7.4 to 8.x and Texas Instruments Z-Stack 3.x.0.";

const EMBERZNET_7_4: u8 = 13;
const NEWEST_EMBERZNET: u32 = 8;

pub fn check(kind: NcpKind, firmware: &str, protocol: u8, known: bool) -> Result<(), String> {
    let (name, accepted) = match kind {
        NcpKind::Ezsp => (
            "EmberZNet",
            protocol >= EMBERZNET_7_4
                && major(firmware).is_some_and(|major| major <= NEWEST_EMBERZNET),
        ),
        NcpKind::Znp => ("Z-Stack", true),
        NcpKind::Deconz => ("deCONZ", false),
        other => (other.name(), false),
    };
    if known && accepted {
        Ok(())
    } else {
        Err(format!(
            "The coordinator's firmware is not supported: {name} {firmware}. {SUPPORTED}"
        ))
    }
}

pub fn check_z_stack(product: u8, firmware: &str) -> Result<(), String> {
    if product == ZSTACK_3X0 {
        Ok(())
    } else {
        Err(format!(
            "The coordinator's firmware is not supported: Z-Stack 3.0.x, version {firmware}. {SUPPORTED}"
        ))
    }
}

fn major(firmware: &str) -> Option<u32> {
    firmware.split('.').next()?.parse().ok()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_refused_firmware_is_named_beside_the_supported_ones() {
        for (kind, firmware, protocol, known, name) in [
            (NcpKind::Deconz, "0x26780700", 1, true, "deCONZ 0x26780700"),
            (NcpKind::Ezsp, "6.10.3.0", 8, true, "EmberZNet 6.10.3.0"),
            (NcpKind::Ezsp, "7.3.1.0", 12, false, "EmberZNet 7.3.1.0"),
            (NcpKind::Ezsp, "9.0.1.0", 19, true, "EmberZNet 9.0.1.0"),
            (NcpKind::Znp, "2.6.3", 2, false, "Z-Stack 2.6.3"),
        ] {
            let refusal = check(kind, firmware, protocol, known).unwrap_err();
            assert!(
                refusal.contains(name) && refusal.contains(SUPPORTED),
                "{refusal}"
            );
        }
    }

    #[test]
    fn supported_firmware_is_accepted() {
        assert!(check(NcpKind::Ezsp, "7.4.3.0", 13, true).is_ok());
        assert!(check(NcpKind::Ezsp, "8.0.2.0", 14, true).is_ok());
        assert!(check(NcpKind::Znp, "2.7.1", 2, true).is_ok());
        assert!(check_z_stack(1, "2.7.1").is_ok());
        assert!(check_z_stack(2, "2.7.2").is_err());
    }
}
