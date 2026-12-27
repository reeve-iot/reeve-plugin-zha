use std::fmt::{self, Display, Formatter};

#[derive(Debug)]
pub enum Problem {
    Other(String),
    Storage(String),
    NetworkLost { known_devices: usize },
    OtherKey,
    RetiredKey,
    ForeignNetwork { found: String },
    ChangedKey,
}

impl Problem {
    pub fn code(&self) -> Option<&'static str> {
        match self {
            Problem::Other(_) => None,
            Problem::Storage(_) => Some("storage"),
            Problem::NetworkLost { .. } => Some("network_lost"),
            Problem::OtherKey | Problem::RetiredKey => Some("network_key"),
            Problem::ChangedKey => Some("changed_key"),
            Problem::ForeignNetwork { .. } => Some("foreign_network"),
        }
    }
}

impl From<String> for Problem {
    fn from(message: String) -> Problem {
        Problem::Other(message)
    }
}

impl From<&str> for Problem {
    fn from(message: &str) -> Problem {
        Problem::Other(message.into())
    }
}

impl Display for Problem {
    fn fmt(&self, text: &mut Formatter<'_>) -> fmt::Result {
        match self {
            Problem::Other(message) => text.write_str(message),
            Problem::Storage(message) => write!(text, "The adapter's stored data cannot be used: {message}"),
            Problem::NetworkLost { known_devices } => write!(
                text,
                "The coordinator reports no network, but the network of this plugin exists and has {known_devices} known devices. The coordinator's memory was erased, or it is another coordinator. Nothing was changed. Connect the former coordinator, or enter a new network key and choose \"Start a new Zigbee network\"; every device must then be paired again."
            ),
            Problem::OtherKey => text.write_str(
                "The network key is not the one of the network of this plugin. Nothing was changed. Enter the former key to continue that network, or choose \"Start a new Zigbee network\" to begin one with this key; every device must then be paired again.",
            ),
            Problem::RetiredKey => text.write_str(
                "This network key was used for an earlier network. A new network needs a key that was never used: enter 32 new random hexadecimal characters.",
            ),
            Problem::ForeignNetwork { found } => write!(
                text,
                "The coordinator already runs another Zigbee network ({found}). It is left as it is. Enter the key of that network if this plugin formed it, or connect another coordinator."
            ),
            Problem::ChangedKey => text.write_str(
                "The coordinator runs the network of this plugin with another network key. It is left as it is. Erase it with the coordinator's own tool, enter a new network key and choose \"Start a new Zigbee network\"; every device must then be paired again.",
            ),
        }
    }
}
