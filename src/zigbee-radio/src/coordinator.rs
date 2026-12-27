use std::sync::{Arc, Mutex};

use zigbee_host::adapter::AdapterInfo;
use zigbee_host::adapter::{Aps, Beacon, EndpointSpec, JoinPolicy};
use zigbee_host::{Adapter, AnyAdapter, Backup, HostError, NetworkInfo, StartMode, StartOutcome};
use zigbee_primitives::{Ieee, Key, NodeId};

pub type Found = Arc<Mutex<Option<NetworkInfo>>>;

pub struct Coordinator {
    adapter: AnyAdapter,
    found: Found,
}

impl Coordinator {
    pub fn new(adapter: AnyAdapter) -> (Coordinator, Found) {
        let found = Found::default();
        let coordinator = Coordinator {
            adapter,
            found: found.clone(),
        };
        (coordinator, found)
    }
}

impl Adapter for Coordinator {
    fn info(&self) -> AdapterInfo {
        self.adapter.info()
    }

    async fn start(&self, mode: StartMode) -> Result<(StartOutcome, NetworkInfo), HostError> {
        let started = self.adapter.start(mode).await;
        if let Err(HostError::NetworkMismatch { .. }) = &started {
            let network = self.adapter.network_info().await?;
            if let Ok(mut found) = self.found.lock() {
                *found = Some(network);
            }
        }
        started
    }

    async fn permit_join(&self, seconds: u8, policy: &JoinPolicy) -> Result<(), HostError> {
        self.adapter.permit_join(seconds, policy).await
    }

    async fn add_join_key(&self, ieee: Ieee, key: Key) -> Result<(), HostError> {
        self.adapter.add_join_key(ieee, key).await
    }

    async fn send_unicast(
        &self,
        nwk: NodeId,
        aps: Aps,
        payload: Vec<u8>,
    ) -> Result<u16, HostError> {
        self.adapter.send_unicast(nwk, aps, payload).await
    }

    async fn send_broadcast(
        &self,
        destination: NodeId,
        aps: Aps,
        payload: Vec<u8>,
    ) -> Result<(), HostError> {
        self.adapter.send_broadcast(destination, aps, payload).await
    }

    async fn network_info(&self) -> Result<NetworkInfo, HostError> {
        self.adapter.network_info().await
    }

    async fn backup(&self) -> Result<Backup, HostError> {
        self.adapter.backup().await
    }

    async fn active_scan(&self, channel_mask: u32) -> Result<Vec<Beacon>, HostError> {
        self.adapter.active_scan(channel_mask).await
    }

    async fn leave(&self) -> Result<(), HostError> {
        self.adapter.leave().await
    }

    async fn energy_scan(&self, channel_mask: u32) -> Result<Vec<(u8, i8)>, HostError> {
        self.adapter.energy_scan(channel_mask).await
    }

    fn set_endpoints(&self, endpoints: Vec<EndpointSpec>) -> bool {
        self.adapter.set_endpoints(endpoints)
    }
}
