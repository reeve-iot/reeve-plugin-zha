mod coordinator;
mod frames;
mod guard;
mod network;
mod problem;
mod protocol;
mod store;
mod support;
mod values;
mod watch;

use std::collections::BTreeMap;
use std::path::Path;
use std::sync::atomic::Ordering;
use std::time::Duration;

use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::signal::unix::{signal, SignalKind};
use tokio::sync::mpsc::{self, UnboundedReceiver, UnboundedSender};
use zigbee_host::port::{self, FlowControl, Port};
use zigbee_host::{
    install_code, probe, Adapter, AnyAdapter, Device, Host, HostConfig, HostError, HostEvent,
    NcpKind, NetworkSettings, RawZcl, StartMode, StartOutcome, HOST_ENDPOINT,
};
use zigbee_primitives::Ieee;
use zigbee_zcl::defs::FieldKind;
use zigbee_zcl::foundation::ReportingConfig;
use zigbee_zcl::{cluster_id, DataType, Direction, FrameType, Value};

use coordinator::Coordinator;
use guard::Guarded;
use problem::Problem;
use protocol::{Description, Event, Failure, Operation, Request};
use store::Store;

const BAUD: u32 = 115_200;
const NEW_NETWORK: &str = "new-network";
const OPEN_ATTEMPTS: u32 = 20;
const OPEN_PAUSE: Duration = Duration::from_millis(100);
const REMOTE_CLUSTERS: [u16; 3] = [
    cluster_id::ON_OFF,
    cluster_id::LEVEL_CONTROL,
    cluster_id::SCENES,
];
const THERMOSTAT_RUNNING_STATE: u16 = 0x0029;
const MEASURED_VALUE: u16 = 0x0000;

type Numbers = BTreeMap<u16, Option<f64>>;

#[tokio::main]
async fn main() {
    tracing_subscriber::fmt()
        .with_writer(std::io::stderr)
        .with_ansi(false)
        .without_time()
        .init();
    let (events, outgoing) = mpsc::unbounded_channel();
    let writer = tokio::spawn(write_events(outgoing));
    let failure = run(&events).await.err();
    let failed = failure.is_some();
    if let Some(problem) = failure {
        let _ = events.send(Event::Failed {
            message: problem.to_string(),
            code: problem.code(),
        });
    }
    drop(events);
    let _ = tokio::time::timeout(std::time::Duration::from_secs(2), writer).await;
    std::process::exit(i32::from(failed));
}

async fn write_events(mut outgoing: UnboundedReceiver<Event>) {
    let mut output = tokio::io::stdout();
    while let Some(event) = outgoing.recv().await {
        let Ok(mut line) = serde_json::to_vec(&event) else {
            continue;
        };
        line.push(b'\n');
        if output.write_all(&line).await.is_err() || output.flush().await.is_err() {
            return;
        }
    }
}

async fn run(events: &UnboundedSender<Event>) -> Result<(), Problem> {
    let arguments: Vec<String> = std::env::args().skip(1).collect();
    let (path, directory, channel, new_network) = match arguments.as_slice() {
        [path, directory, channel] => (path, directory, channel, false),
        [path, directory, channel, option] if option == NEW_NETWORK => {
            (path, directory, channel, true)
        }
        _ => return Err("usage: zigbee-radio <port> <directory> <channel> [new-network]".into()),
    };
    let channel = channel
        .parse()
        .map_err(|_| format!("{channel} is not a Zigbee channel."))?;
    let key = std::env::var("ZIGBEE_NETWORK_KEY").map_err(|_| "No network key is configured.")?;
    let settings = network::settings(&key, channel)?;
    let identity = settings.extended_pan_id.to_string();
    let mut store = Store::open(Path::new(directory), &identity)?;

    let kind;
    let may_form;
    if new_network {
        store.check_replacement()?;
        kind = detect(path).await?;
        match start(path, kind, &settings, &store, false).await {
            Ok((host, _)) => stop(&host).await,
            Err(Problem::NetworkLost { .. }) => {}
            Err(problem) => return Err(problem),
        }
        store.replace()?;
        may_form = true;
    } else {
        may_form = store.may_form()?;
        kind = detect(path).await?;
        if may_form {
            store.begin()?;
        }
    }

    let (host, received) = start(path, kind, &settings, &store, may_form).await?;
    let result = match store.finish() {
        Ok(()) => serve(&host, received, events).await.map_err(Problem::from),
        Err(problem) => Err(problem),
    };
    stop(&host).await;
    result
}

async fn stop(host: &Host<Coordinator>) {
    if let Err(error) = host.shutdown().await {
        tracing::error!(%error, "writing the device list");
    }
}

type Running = (Host<Coordinator>, UnboundedReceiver<HostEvent>);

async fn start(
    path: &str,
    kind: NcpKind,
    settings: &NetworkSettings,
    store: &Store,
    may_form: bool,
) -> Result<Running, Problem> {
    let mut settings = settings.clone();
    let mut may_form = may_form;
    let mut other_pan_id = false;
    loop {
        let io = open(path).await?;
        let (io, stopped) = Guarded::new(io, kind, may_form);
        let (adapter, adapter_events) = AnyAdapter::connect(io, kind).await.map_err(describe)?;
        let (coordinator, found) = Coordinator::new(adapter);
        let config = HostConfig {
            store_path: Some(store.devices()),
            ..HostConfig::default()
        };
        let mode = StartMode::Normal {
            settings: settings.clone(),
            replace_other: false,
        };
        let error = match Host::start(coordinator, adapter_events, mode, config).await {
            Ok(running) => return Ok(running),
            Err(error) => error,
        };
        if stopped.load(Ordering::SeqCst) {
            return Err(Problem::NetworkLost {
                known_devices: store.known_devices(),
            });
        }
        let found = found.lock().ok().and_then(|mut found| found.take());
        match (error, found) {
            (HostError::NetworkMismatch { found: described }, Some(network)) => {
                if network.extended_pan_id != settings.extended_pan_id {
                    return Err(Problem::ForeignNetwork { found: described });
                }
                if other_pan_id || network.pan_id == settings.pan_id {
                    return Err(Problem::ChangedKey);
                }
                tracing::info!("the network has changed its PAN id");
                settings.pan_id = network.pan_id;
                other_pan_id = true;
                may_form = false;
            }
            (error, _) => return Err(describe(error).into()),
        }
    }
}

async fn open(path: &str) -> Result<Port, String> {
    let mut attempts = 0;
    loop {
        attempts += 1;
        match port::open(path, BAUD, FlowControl::None).await {
            Ok(io) => return Ok(io),
            Err(error) if attempts == OPEN_ATTEMPTS => {
                return Err(format!(
                    "The coordinator at {path} cannot be opened: {error}"
                ))
            }
            Err(_) => tokio::time::sleep(OPEN_PAUSE).await,
        }
    }
}

async fn detect(path: &str) -> Result<NcpKind, String> {
    let found = probe::probe_any(path, BAUD)
        .await
        .map_err(|error| format!("The coordinator at {path} cannot be reached: {error}"))?
        .ok_or_else(|| format!("No Zigbee coordinator answered on {path}. {} On USB they are addressed at {BAUD} baud.", support::SUPPORTED))?;
    support::check(found.kind, &found.firmware, found.protocol, found.supported)?;
    Ok(found.kind)
}

fn describe(error: HostError) -> String {
    format!("The coordinator did not start: {error}.")
}

async fn serve(
    host: &Host<Coordinator>,
    mut received: UnboundedReceiver<HostEvent>,
    events: &UnboundedSender<Event>,
) -> Result<(), String> {
    let mut requests = BufReader::new(tokio::io::stdin()).lines();
    let mut vendor_frame = false;
    let silence = watch::until_silent(|| async { host.adapter().network_info().await.map(|_| ()) });
    tokio::pin!(silence);
    let mut terminate = signal(SignalKind::terminate()).map_err(|error| error.to_string())?;
    loop {
        tokio::select! {
            event = received.recv() => match event {
                Some(HostEvent::AdapterFailed { reason }) => return Err(format!("The coordinator stopped answering: {reason}.")),
                Some(HostEvent::Frame { ieee, link, frame }) => {
                    vendor_frame = is_vendor_specific(&frame);
                    if frames::FORWARDED.contains(&link.cluster) {
                        if let Some((command, payload)) = frames::cluster_command(&frame) {
                            let _ = events.send(Event::Frame {
                                ieee: ieee.to_string(),
                                endpoint: link.source_endpoint,
                                cluster: link.cluster,
                                command,
                                payload: frames::to_hex(payload),
                            });
                        }
                    }
                }
                Some(HostEvent::Attributes { .. } | HostEvent::Command { .. }) if vendor_frame => {}
                Some(event) => forward(host, event, events),
                None => return Err("The coordinator connection ended.".into()),
            },
            line = requests.next_line() => match line {
                Ok(Some(line)) => accept(host, &line, events),
                _ => return Ok(()),
            },
            reason = &mut silence => return Err(format!("The coordinator stopped answering: {reason}.")),
            _ = terminate.recv() => return Ok(()),
        }
    }
}

fn is_vendor_specific(frame: &[u8]) -> bool {
    frame.first().is_some_and(|control| control & 0x04 != 0)
}

fn forward(host: &Host<Coordinator>, event: HostEvent, events: &UnboundedSender<Event>) {
    let send = |event| {
        let _ = events.send(event);
    };
    match event {
        HostEvent::Started {
            outcome,
            network,
            adapter,
        } => {
            send(Event::Started {
                coordinator: network.ieee.to_string(),
                kind: adapter.kind.into(),
                firmware: adapter.firmware,
                channel: network.channel,
                formed: outcome == StartOutcome::Formed,
            });
            for device in host
                .devices()
                .iter()
                .filter(|device| device.interview.is_done())
            {
                send(Event::Device {
                    device: device.into(),
                    interviewed: false,
                });
            }
        }
        HostEvent::PermitJoin { seconds, .. } => send(Event::Permit { seconds }),
        HostEvent::DeviceJoined { ieee, .. } => send(Event::Joined {
            ieee: ieee.to_string(),
        }),
        HostEvent::DeviceAnnounced { ieee, .. } => send(Event::Seen {
            ieee: ieee.to_string(),
        }),
        HostEvent::DeviceLeft { ieee } | HostEvent::DeviceRemoved { ieee, .. } => {
            send(Event::Left {
                ieee: ieee.to_string(),
            })
        }
        HostEvent::InterviewFailed { ieee, error, .. } => send(Event::InterviewFailed {
            ieee: ieee.to_string(),
            message: error,
        }),
        HostEvent::InterviewDone { device } => {
            let host = host.clone();
            let events = events.clone();
            tokio::spawn(async move {
                configure(&host, &device).await;
                let _ = events.send(Event::Device {
                    device: Description::from(&*device),
                    interviewed: true,
                });
            });
        }
        HostEvent::Attributes {
            ieee,
            endpoint,
            cluster,
            attributes,
            ..
        } => send(Event::Attributes {
            ieee: ieee.to_string(),
            endpoint,
            cluster,
            values: numbers(attributes.iter().map(|(id, value)| (*id, value))),
        }),
        HostEvent::Command {
            ieee,
            endpoint,
            cluster,
            command,
            fields,
            from_server,
            ..
        } => send(Event::Command {
            ieee: ieee.to_string(),
            endpoint,
            cluster,
            command,
            fields: fields
                .iter()
                .filter(|(_, value)| values::is_numeric(value))
                .map(|(name, value)| ((*name).to_string(), values::number(value)))
                .collect(),
            from_server,
        }),
        _ => {}
    }
}

fn numbers<'a>(attributes: impl Iterator<Item = (u16, &'a Value)>) -> Numbers {
    attributes
        .filter(|(_, value)| values::is_numeric(value))
        .map(|(id, value)| (id, values::number(value)))
        .collect()
}

async fn configure(host: &Host<Coordinator>, device: &Device) {
    for endpoint in &device.endpoints {
        for cluster in REMOTE_CLUSTERS {
            if endpoint.output_clusters.contains(&cluster) {
                if let Err(error) = host
                    .bind_to_host(device.ieee, endpoint.endpoint, cluster)
                    .await
                {
                    tracing::warn!(ieee = %device.ieee, cluster, %error, "binding a remote control");
                }
            }
        }
        for (cluster, attribute, data_type, change) in [
            (
                cluster_id::CARBON_DIOXIDE_MEASUREMENT,
                MEASURED_VALUE,
                DataType::Single,
                Some(0.000_05),
            ),
            (
                cluster_id::PM25_MEASUREMENT,
                MEASURED_VALUE,
                DataType::Single,
                Some(1.0),
            ),
            (
                cluster_id::THERMOSTAT,
                THERMOSTAT_RUNNING_STATE,
                DataType::Map16,
                None,
            ),
        ] {
            if endpoint.input_clusters.contains(&cluster) {
                let report = ReportingConfig {
                    attribute,
                    data_type,
                    min_interval: 10,
                    max_interval: 3600,
                    reportable_change: change.map(|value| Value::Float(data_type, value)),
                };
                if let Err(error) =
                    report_to_host(host, device.ieee, endpoint.endpoint, cluster, report).await
                {
                    tracing::warn!(ieee = %device.ieee, cluster, %error, "configuring reports");
                }
            }
        }
    }
}

async fn report_to_host(
    host: &Host<Coordinator>,
    ieee: Ieee,
    endpoint: u8,
    cluster: u16,
    report: ReportingConfig,
) -> Result<(), HostError> {
    host.bind_to_host(ieee, endpoint, cluster).await?;
    host.configure_reporting(ieee, endpoint, cluster, vec![report])
        .await
        .map(|_| ())
}

fn accept(host: &Host<Coordinator>, line: &str, events: &UnboundedSender<Event>) {
    let request: Request = match serde_json::from_str(line) {
        Ok(request) => request,
        Err(error) => {
            tracing::error!(%error, "a request cannot be read");
            return;
        }
    };
    let host = host.clone();
    let events = events.clone();
    tokio::spawn(async move {
        let id = request.id;
        let (error, values) = match perform(&host, request.operation).await {
            Ok(values) => (None, values),
            Err(failure) => (Some(failure), None),
        };
        let _ = events.send(Event::Response { id, error, values });
    });
}

async fn perform(
    host: &Host<Coordinator>,
    operation: Operation,
) -> Result<Option<Numbers>, Failure> {
    match operation {
        Operation::Permit { seconds } => host.permit_join(seconds, None).await.map_err(failure)?,
        Operation::InstallCode { ieee, code } => {
            let code = install_code::parse_hex(&code).map_err(invalid)?;
            host.add_install_code(address(&ieee)?, &code)
                .await
                .map_err(failure)?;
        }
        Operation::Command {
            ieee,
            endpoint,
            cluster,
            name,
            values,
        } => command(host, address(&ieee)?, endpoint, cluster, &name, &values).await?,
        Operation::Write {
            ieee,
            endpoint,
            cluster,
            attribute,
            value,
        } => {
            let definition = zigbee_zcl::cluster(cluster)
                .and_then(|cluster| cluster.attribute(attribute))
                .ok_or_else(|| invalid("unknown attribute"))?;
            let value = values::value(definition.data_type, value).map_err(invalid)?;
            let records = host
                .write_attributes(address(&ieee)?, endpoint, cluster, vec![(attribute, value)])
                .await
                .map_err(failure)?;
            if let Some((status, _)) = records.iter().find(|(status, _)| *status != 0) {
                return Err(refused(definition.name, u64::from(*status)));
            }
        }
        Operation::Read {
            ieee,
            endpoint,
            cluster,
            attributes,
        } => {
            let records = host
                .read_attributes(address(&ieee)?, endpoint, cluster, &attributes)
                .await
                .map_err(failure)?;
            return Ok(Some(numbers(records.iter().filter_map(|record| {
                record.value.as_ref().map(|value| (record.attribute, value))
            }))));
        }
        Operation::Send {
            ieee,
            endpoint,
            cluster,
            command,
            payload,
        } => {
            let payload = frames::from_hex(&payload)
                .ok_or_else(|| invalid("the payload is not hexadecimal"))?;
            let request = RawZcl {
                endpoint,
                cluster,
                frame: frames::to_server(command, &payload),
                profile: None,
                source_endpoint: HOST_ENDPOINT,
                response: false,
                timeout: None,
            };
            host.zcl_raw(address(&ieee)?, request)
                .await
                .map_err(failure)?;
        }
        Operation::Interview { ieee } => host.reinterview(address(&ieee)?).map_err(failure)?,
        Operation::Remove { ieee, force } => {
            host.remove(address(&ieee)?, force).await.map_err(failure)?
        }
    }
    Ok(None)
}

async fn command(
    host: &Host<Coordinator>,
    ieee: Ieee,
    endpoint: u8,
    cluster: u16,
    name: &str,
    numbers: &[f64],
) -> Result<(), Failure> {
    let definition = zigbee_zcl::cluster(cluster)
        .and_then(|cluster| cluster.command_by_name(Direction::ClientToServer, name))
        .ok_or_else(|| invalid("unknown command"))?;
    let fields = definition
        .fields
        .iter()
        .zip(numbers)
        .map(|(field, number)| match field.kind {
            FieldKind::Value(kind) => values::value(kind, *number).map_err(invalid),
            _ => Err(invalid("the command takes a field that is not a number")),
        })
        .collect::<Result<Vec<Value>, Failure>>()?;
    let reply = host
        .command(ieee, endpoint, cluster, name, &fields)
        .await
        .map_err(failure)?;
    if reply.header.frame_type != FrameType::Cluster {
        return Ok(());
    }
    let answered = zigbee_zcl::cluster(cluster)
        .and_then(|cluster| cluster.command(Direction::ServerToClient, reply.header.command))
        .and_then(|response| response.decode(&reply.payload).ok())
        .unwrap_or_default();
    match answered
        .iter()
        .find(|(field, _)| *field == "status")
        .and_then(|(_, value)| value.as_u64())
    {
        Some(status) if status != 0 => Err(refused(name, status)),
        _ => Ok(()),
    }
}

fn address(text: &str) -> Result<Ieee, Failure> {
    text.parse()
        .map_err(|_| invalid(format!("{text} is not an IEEE address")))
}

fn invalid(message: impl ToString) -> Failure {
    Failure {
        code: "invalid",
        message: message.to_string(),
    }
}

fn refused(what: &str, status: u64) -> Failure {
    Failure {
        code: "refused",
        message: format!("the device refused {what} with status {status:#04x}"),
    }
}

fn failure(error: HostError) -> Failure {
    let code = match error {
        HostError::UnknownDevice(_) => "unknown_device",
        HostError::Timeout(_) => "timeout",
        HostError::DeliveryFailed(_) => "undelivered",
        HostError::Status { .. } => "refused",
        HostError::Invalid(_) => "invalid",
        _ => {
            return Failure {
                code: "coordinator",
                message: format!("The Zigbee coordinator failed: {error}. A command may still have been carried out."),
            }
        }
    };
    Failure {
        code,
        message: error.to_string(),
    }
}
