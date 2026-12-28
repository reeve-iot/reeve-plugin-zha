use std::collections::BTreeMap;

use serde::{Deserialize, Serialize};
use zigbee_host::Device;

#[derive(Debug, Deserialize)]
pub struct Request {
    pub id: u64,
    pub within: Option<f64>,
    #[serde(flatten)]
    pub operation: Operation,
}

#[derive(Debug, Deserialize)]
#[serde(tag = "op", rename_all = "camelCase")]
pub enum Operation {
    Permit {
        seconds: u8,
        ieee: Option<String>,
        code: Option<String>,
    },
    Command {
        ieee: String,
        endpoint: u8,
        cluster: u16,
        name: String,
        values: Vec<f64>,
    },
    Write {
        ieee: String,
        endpoint: u8,
        cluster: u16,
        attribute: u16,
        value: f64,
    },
    Read {
        ieee: String,
        endpoint: u8,
        cluster: u16,
        attributes: Vec<u16>,
    },
    Send {
        ieee: String,
        endpoint: u8,
        cluster: u16,
        command: u8,
        payload: String,
    },
    Interview {
        ieee: String,
    },
    Remove {
        ieee: String,
        force: bool,
    },
}

#[derive(Debug, Serialize)]
#[serde(
    tag = "event",
    rename_all = "camelCase",
    rename_all_fields = "camelCase"
)]
pub enum Event {
    Started {
        coordinator: String,
        kind: String,
        firmware: String,
        channel: u8,
        formed: bool,
        devices: usize,
    },
    Failed {
        message: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        code: Option<&'static str>,
    },
    Permit {
        seconds: u8,
    },
    Joined {
        ieee: String,
        rejoin: Option<bool>,
    },
    Notice {
        code: Option<&'static str>,
        message: Option<&'static str>,
    },
    Left {
        ieee: String,
    },
    Removed {
        ieee: String,
    },
    InterviewFailed {
        ieee: String,
        message: String,
    },
    Device {
        device: Description,
        interviewed: bool,
    },
    Attributes {
        ieee: String,
        endpoint: u8,
        cluster: u16,
        values: BTreeMap<u16, Option<f64>>,
    },
    Command {
        ieee: String,
        endpoint: u8,
        cluster: u16,
        command: u8,
        fields: BTreeMap<String, Option<f64>>,
        from_server: bool,
    },
    Frame {
        ieee: String,
        endpoint: u8,
        cluster: u16,
        command: u8,
        payload: String,
    },
    Seen {
        ieee: String,
    },
    Response {
        id: u64,
        #[serde(skip_serializing_if = "Option::is_none")]
        error: Option<Failure>,
        #[serde(skip_serializing_if = "Option::is_none")]
        values: Option<BTreeMap<u16, Option<f64>>>,
    },
}

#[derive(Debug, Serialize)]
pub struct Failure {
    pub code: &'static str,
    pub message: String,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Description {
    pub ieee: String,
    pub manufacturer: Option<String>,
    pub model: Option<String>,
    pub sleepy: bool,
    pub zone_type: Option<u16>,
    pub endpoints: Vec<Endpoint>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Endpoint {
    pub id: u8,
    pub profile: u16,
    pub device_id: u16,
    pub inputs: Vec<u16>,
    pub outputs: Vec<u16>,
}

impl From<&Device> for Description {
    fn from(device: &Device) -> Self {
        Description {
            ieee: device.ieee.to_string(),
            manufacturer: device.manufacturer.clone(),
            model: device.model.clone(),
            sleepy: device.is_sleepy(),
            zone_type: device.ias_zone_type,
            endpoints: device
                .endpoints
                .iter()
                .map(|endpoint| Endpoint {
                    id: endpoint.endpoint,
                    profile: endpoint.profile_id,
                    device_id: endpoint.device_id,
                    inputs: endpoint.input_clusters.clone(),
                    outputs: endpoint.output_clusters.clone(),
                })
                .collect(),
        }
    }
}
