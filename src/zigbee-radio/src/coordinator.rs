use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

use tokio::sync::mpsc::{self, UnboundedReceiver};
use zigbee_host::adapter::AdapterInfo;
use zigbee_host::adapter::{Aps, Beacon, EndpointSpec, JoinPolicy};
use zigbee_host::AdapterEvent;
use zigbee_host::{
    Adapter, AnyAdapter, Backup, HostError, NcpKind, NetworkInfo, StartMode, StartOutcome,
};
use zigbee_primitives::{Ieee, Key, NodeId};

#[derive(Default)]
pub struct Observed {
    pub other_network: Mutex<Option<NetworkInfo>>,
}

pub fn without_departures(
    mut events: UnboundedReceiver<AdapterEvent>,
) -> (UnboundedReceiver<AdapterEvent>, UnboundedReceiver<Ieee>) {
    let (kept, remaining) = mpsc::unbounded_channel();
    let (departed, departures) = mpsc::unbounded_channel();
    tokio::spawn(async move {
        while let Some(event) = events.recv().await {
            let passed = match event {
                AdapterEvent::Left { ieee, .. } => departed.send(ieee).is_ok(),
                event => kept.send(event).is_ok(),
            };
            if !passed {
                return;
            }
        }
    });
    (remaining, departures)
}

pub struct Coordinator {
    adapter: AnyAdapter,
    observed: Arc<Observed>,
    install_code_only: AtomicBool,
}

impl Coordinator {
    pub fn new(adapter: AnyAdapter) -> (Coordinator, Arc<Observed>) {
        let observed = Arc::<Observed>::default();
        let coordinator = Coordinator {
            adapter,
            observed: observed.clone(),
            install_code_only: AtomicBool::new(false),
        };
        (coordinator, observed)
    }

    pub fn admit_only_install_codes(&self, only: bool) {
        self.install_code_only.store(only, Ordering::SeqCst);
    }

    pub fn tells_rejoins(&self) -> bool {
        self.adapter.kind() == NcpKind::Ezsp
    }

    pub async fn frame_counter(&self) -> Option<u32> {
        match self.adapter.backup().await {
            Ok(backup) => Some(backup.network_key.frame_counter),
            Err(_) => {
                tracing::warn!("the frame counter of the network cannot be read");
                None
            }
        }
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
            if let Ok(mut observed) = self.observed.other_network.lock() {
                *observed = Some(network);
            }
        }
        started
    }

    async fn permit_join(&self, seconds: u8, policy: &JoinPolicy) -> Result<(), HostError> {
        let policy = JoinPolicy {
            install_code_only: self.install_code_only.load(Ordering::SeqCst),
            ..policy.clone()
        };
        self.adapter.permit_join(seconds, &policy).await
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
