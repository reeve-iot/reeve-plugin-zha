use std::collections::HashMap;
use std::sync::atomic::{AtomicU8, Ordering};
use std::sync::{Mutex, MutexGuard, PoisonError};
use std::time::Duration;

use tokio::sync::oneshot;
use zigbee_host::{FrameLink, Host, HostError, RawAps, HOST_ENDPOINT};
use zigbee_primitives::Ieee;
use zigbee_zcl::foundation::{id, Global, ReadRecord};
use zigbee_zcl::{cluster_id, Direction, Frame, FrameType, Value};

use crate::coordinator::Coordinator;

const PATIENCE: Duration = Duration::from_secs(10);
const PATIENCE_WITH_SLEEPY_DEVICES: Duration = Duration::from_secs(20);
const SUCCESS: u8 = 0;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Target {
    pub ieee: Ieee,
    pub endpoint: u8,
    pub cluster: u16,
}

#[derive(Debug, PartialEq)]
pub enum Answer {
    Status(u8),
    Values(Vec<ReadRecord>),
}

struct Question {
    frame_type: FrameType,
    command: u8,
    answered: oneshot::Sender<Answer>,
}

#[derive(Default)]
pub struct Requests {
    pending: Mutex<HashMap<(Target, u8), Question>>,
    sequence: AtomicU8,
}

struct Waiting<'a> {
    requests: &'a Requests,
    key: (Target, u8),
}

impl Drop for Waiting<'_> {
    fn drop(&mut self) {
        self.requests.pending().remove(&self.key);
    }
}

impl Requests {
    fn pending(&self) -> MutexGuard<'_, HashMap<(Target, u8), Question>> {
        self.pending.lock().unwrap_or_else(PoisonError::into_inner)
    }

    pub async fn ask(
        &self,
        host: &Host<Coordinator>,
        target: Target,
        frame_type: FrameType,
        command: u8,
        payload: Vec<u8>,
    ) -> Result<Answer, HostError> {
        let device = host
            .device(target.ieee)
            .ok_or(HostError::UnknownDevice(target.ieee))?;
        let patience = if device.is_sleepy() {
            PATIENCE_WITH_SLEEPY_DEVICES
        } else {
            PATIENCE
        };
        let sequence = self.sequence.fetch_add(1, Ordering::Relaxed);
        let frame = match frame_type {
            FrameType::Global => {
                Frame::global(Direction::ClientToServer, sequence, command, payload)
            }
            FrameType::Cluster => {
                Frame::cluster(Direction::ClientToServer, sequence, command, payload)
            }
        };
        let (answered, answer) = oneshot::channel();
        let waiting = Waiting {
            requests: self,
            key: (target, sequence),
        };
        self.pending().insert(
            waiting.key,
            Question {
                frame_type,
                command,
                answered,
            },
        );
        let sending = host.send_raw(
            target.ieee,
            RawAps {
                endpoint: target.endpoint,
                source_endpoint: HOST_ENDPOINT,
                profile: device.profile_of(target.endpoint),
                cluster: target.cluster,
                payload: frame.encode(),
                timeout: Some(patience),
            },
        );
        let answering = async {
            tokio::pin!(answer);
            tokio::select! {
                biased;
                answer = &mut answer => return answer.map_err(|_| HostError::Stopped),
                sent = sending => sent?,
            }
            answer.await.map_err(|_| HostError::Stopped)
        };
        tokio::time::timeout(patience, answering)
            .await
            .unwrap_or(Err(HostError::Timeout(device.nwk)))
    }

    pub fn receive(&self, ieee: Ieee, link: &FrameLink, bytes: &[u8]) {
        let Ok(frame) = Frame::parse(bytes) else {
            return;
        };
        let key = (
            Target {
                ieee,
                endpoint: link.source_endpoint,
                cluster: link.cluster,
            },
            frame.header.seq,
        );
        let mut pending = self.pending();
        let Some(question) = pending.get(&key) else {
            return;
        };
        let Some(answer) = answer_to(question.frame_type, question.command, link.cluster, &frame)
        else {
            return;
        };
        if let Some(question) = pending.remove(&key) {
            let _ = question.answered.send(answer);
        }
    }
}

fn answer_to(asked: FrameType, command: u8, cluster: u16, frame: &Frame) -> Option<Answer> {
    if frame.header.manufacturer.is_some() {
        return None;
    }
    if frame.header.frame_type == FrameType::Cluster {
        return (asked == FrameType::Cluster
            && cluster == cluster_id::DOOR_LOCK
            && frame.header.direction == Direction::ServerToClient
            && frame.header.command == command)
            .then(|| status_of(cluster, frame))
            .flatten()
            .map(Answer::Status);
    }
    match (
        asked,
        command,
        Global::decode(frame.header.command, &frame.payload).ok()?,
    ) {
        (
            _,
            _,
            Global::DefaultResponse {
                command: named,
                status,
            },
        ) if named == command => Some(Answer::Status(status)),
        (FrameType::Global, id::READ_ATTRIBUTES, Global::ReadAttributesResponse(records)) => {
            Some(Answer::Values(records))
        }
        (FrameType::Global, id::WRITE_ATTRIBUTES, Global::WriteAttributesResponse(records)) => {
            records
                .iter()
                .map(|(status, _)| *status)
                .reduce(|first, next| if first == SUCCESS { next } else { first })
                .map(Answer::Status)
        }
        _ => None,
    }
}

fn status_of(cluster: u16, frame: &Frame) -> Option<u8> {
    let fields = zigbee_zcl::cluster(cluster)?
        .command(Direction::ServerToClient, frame.header.command)?
        .decode(&frame.payload)
        .ok()?;
    fields
        .iter()
        .find(|(name, _)| *name == "status")
        .and_then(|(_, value)| Value::as_u64(value))
        .and_then(|status| u8::try_from(status).ok())
}

#[cfg(test)]
mod tests {
    use super::*;

    const ON_OFF: u16 = cluster_id::ON_OFF;
    const LOCK: u16 = cluster_id::DOOR_LOCK;

    fn global(command: u8, payload: &[u8]) -> Frame {
        Frame::global(Direction::ServerToClient, 9, command, payload.to_vec())
    }

    fn cluster(direction: Direction, command: u8, payload: &[u8]) -> Frame {
        Frame::cluster(direction, 9, command, payload.to_vec())
    }

    #[test]
    fn a_command_is_answered_by_the_default_response_that_names_it() {
        let answer = |frame| answer_to(FrameType::Cluster, 1, ON_OFF, &frame);
        assert_eq!(answer(global(0x0B, &[1, 0])), Some(Answer::Status(0)));
        assert_eq!(answer(global(0x0B, &[1, 0x81])), Some(Answer::Status(0x81)));
        assert_eq!(answer(global(0x0B, &[2, 0])), None);
        assert_eq!(answer(global(0x0B, &[1])), None);
        assert_eq!(answer(global(0x0A, &[0, 0, 0x10, 1])), None);
        assert_eq!(answer(cluster(Direction::ClientToServer, 1, &[])), None);
        assert_eq!(answer(cluster(Direction::ServerToClient, 1, &[0])), None);
    }

    #[test]
    fn a_lock_answers_with_a_readable_status() {
        let answer = |frame| answer_to(FrameType::Cluster, 1, LOCK, &frame);
        assert_eq!(
            answer(cluster(Direction::ServerToClient, 1, &[0])),
            Some(Answer::Status(0))
        );
        assert_eq!(
            answer(cluster(Direction::ServerToClient, 1, &[1])),
            Some(Answer::Status(1))
        );
        assert_eq!(answer(cluster(Direction::ServerToClient, 1, &[])), None);
        assert_eq!(answer(cluster(Direction::ServerToClient, 0, &[0])), None);
        assert_eq!(answer(cluster(Direction::ClientToServer, 1, &[0])), None);
    }

    #[test]
    fn a_write_is_answered_by_its_own_response_with_a_status() {
        let answer = |frame| answer_to(FrameType::Global, id::WRITE_ATTRIBUTES, LOCK, &frame);
        assert_eq!(answer(global(0x04, &[0])), Some(Answer::Status(0)));
        assert_eq!(
            answer(global(0x04, &[0x87, 0x12, 0])),
            Some(Answer::Status(0x87))
        );
        assert_eq!(answer(global(0x04, &[])), None);
        assert_eq!(answer(global(0x01, &[0, 0, 0x86])), None);
    }

    #[test]
    fn a_read_is_not_answered_by_a_report() {
        let answer = |frame| answer_to(FrameType::Global, id::READ_ATTRIBUTES, ON_OFF, &frame);
        assert_eq!(answer(global(0x0A, &[0, 0, 0x10, 1])), None);
        assert!(matches!(
            answer(global(0x01, &[0, 0, 0, 0x10, 1])),
            Some(Answer::Values(records)) if records.len() == 1
        ));
    }
}
