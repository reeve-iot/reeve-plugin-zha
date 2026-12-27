use std::pin::Pin;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::task::{Context, Poll};

use tokio::io::{AsyncRead, AsyncWrite, ReadBuf};
use zigbee_ezsp::frame::{detect_command_format, parse};
use zigbee_ezsp::ids::frame as ezsp;
use zigbee_host::NcpKind;
use zigbee_znp::ids::{app_cnf, commissioning, nv, subsystem, sys};

const ERASES_OR_FORMS: [u16; 4] = [
    ezsp::SET_INITIAL_SECURITY_STATE,
    ezsp::CLEAR_KEY_TABLE,
    ezsp::FORM_NETWORK,
    ezsp::LEAVE_NETWORK,
];

enum Commands {
    Ezsp(zigbee_ash::Decoder),
    Znp(zigbee_znp::Decoder),
}

impl Commands {
    fn endanger_the_network(&mut self, bytes: &[u8]) -> bool {
        match self {
            Commands::Ezsp(decoder) => bytes.iter().fold(false, |found, byte| {
                let endangers = match decoder.push(*byte) {
                    Some(Ok(zigbee_ash::Frame::Data { payload, .. })) => {
                        parse(&payload, detect_command_format(&payload))
                            .is_ok_and(|header| ERASES_OR_FORMS.contains(&header.frame_id))
                    }
                    _ => false,
                };
                found || endangers
            }),
            Commands::Znp(decoder) => {
                decoder
                    .push(bytes)
                    .iter()
                    .fold(false, |found, decoded| match decoded {
                        zigbee_znp::Decoded::Frame(frame) => found || clears_or_forms(frame),
                        _ => found,
                    })
            }
        }
    }
}

fn clears_or_forms(frame: &zigbee_znp::Frame) -> bool {
    match (frame.subsystem, frame.id, frame.data.as_slice()) {
        (subsystem::SYS, sys::OSAL_NV_WRITE, [low, high, _, _, value @ ..]) => {
            u16::from_le_bytes([*low, *high]) == nv::STARTUP_OPTION
                && value.iter().any(|byte| *byte != 0)
        }
        (subsystem::APP_CNF, app_cnf::BDB_START_COMMISSIONING, [mode, ..]) => {
            mode & commissioning::FORMATION != 0
        }
        _ => false,
    }
}

pub struct Guarded<T> {
    port: T,
    commands: Option<Commands>,
    examined: usize,
    stopped: Arc<AtomicBool>,
}

impl<T> Guarded<T> {
    pub fn new(port: T, kind: NcpKind, may_form: bool) -> (Guarded<T>, Arc<AtomicBool>) {
        let commands = match kind {
            _ if may_form => None,
            NcpKind::Znp => Some(Commands::Znp(zigbee_znp::Decoder::new())),
            _ => Some(Commands::Ezsp(zigbee_ash::Decoder::new())),
        };
        let stopped = Arc::new(AtomicBool::new(false));
        let guarded = Guarded {
            port,
            commands,
            examined: 0,
            stopped: stopped.clone(),
        };
        (guarded, stopped)
    }
}

impl<T: AsyncRead + Unpin> AsyncRead for Guarded<T> {
    fn poll_read(
        mut self: Pin<&mut Self>,
        context: &mut Context<'_>,
        buffer: &mut ReadBuf<'_>,
    ) -> Poll<std::io::Result<()>> {
        Pin::new(&mut self.port).poll_read(context, buffer)
    }
}

impl<T: AsyncWrite + Unpin> AsyncWrite for Guarded<T> {
    fn poll_write(
        mut self: Pin<&mut Self>,
        context: &mut Context<'_>,
        bytes: &[u8],
    ) -> Poll<std::io::Result<usize>> {
        let examined = self.examined.min(bytes.len());
        if let Some(commands) = &mut self.commands {
            if commands.endanger_the_network(&bytes[examined..]) {
                self.stopped.store(true, Ordering::SeqCst);
            }
        }
        if self.stopped.load(Ordering::SeqCst) {
            return Poll::Ready(Err(std::io::Error::other(
                "the coordinator holds no network",
            )));
        }
        self.examined = self.examined.max(bytes.len());
        let written = Pin::new(&mut self.port).poll_write(context, bytes);
        if let Poll::Ready(Ok(count)) = written {
            self.examined -= count;
        }
        written
    }

    fn poll_flush(
        mut self: Pin<&mut Self>,
        context: &mut Context<'_>,
    ) -> Poll<std::io::Result<()>> {
        Pin::new(&mut self.port).poll_flush(context)
    }

    fn poll_shutdown(
        mut self: Pin<&mut Self>,
        context: &mut Context<'_>,
    ) -> Poll<std::io::Result<()>> {
        Pin::new(&mut self.port).poll_shutdown(context)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use tokio::io::{AsyncReadExt, AsyncWriteExt};
    use zigbee_ezsp::frame::{encode, Format};

    fn ezsp(id: u16) -> Vec<u8> {
        zigbee_ash::Frame::Data {
            frm_num: 1,
            re_tx: false,
            ack_num: 2,
            payload: encode(Format::Extended, 7, 0, id, &[0; 20]),
        }
        .encode()
    }

    fn znp(subsystem: u8, id: u8, data: &[u8]) -> Vec<u8> {
        zigbee_znp::Frame::new(zigbee_znp::Kind::Sreq, subsystem, id, data.to_vec())
            .encode()
            .unwrap()
    }

    async fn passes(kind: NcpKind, may_form: bool, frame: &[u8]) -> bool {
        let (near, mut far) = tokio::io::duplex(3);
        let (mut guarded, stopped) = Guarded::new(near, kind, may_form);
        let reader = tokio::spawn(async move {
            let mut received = Vec::new();
            far.read_to_end(&mut received).await.unwrap();
            received
        });
        let written = guarded.write_all(frame).await;
        drop(guarded);
        let received = reader.await.unwrap();
        assert_eq!(written.is_err(), stopped.load(Ordering::SeqCst));
        assert_eq!(received, if written.is_ok() { frame } else { &[] });
        written.is_ok()
    }

    #[tokio::test]
    async fn no_command_that_erases_or_forms_a_network_reaches_the_coordinator() {
        for id in ERASES_OR_FORMS {
            assert!(!passes(NcpKind::Ezsp, false, &ezsp(id)).await);
            assert!(passes(NcpKind::Ezsp, true, &ezsp(id)).await);
        }
        for frame in [
            znp(subsystem::SYS, sys::OSAL_NV_WRITE, &[3, 0, 0, 1, 3]),
            znp(subsystem::APP_CNF, app_cnf::BDB_START_COMMISSIONING, &[4]),
        ] {
            assert!(!passes(NcpKind::Znp, false, &frame).await);
            assert!(passes(NcpKind::Znp, true, &frame).await);
        }
    }

    #[tokio::test]
    async fn everything_else_passes_unchanged() {
        assert!(passes(NcpKind::Ezsp, false, &ezsp(ezsp::NETWORK_INIT)).await);
        for frame in [
            znp(subsystem::SYS, sys::OSAL_NV_WRITE, &[3, 0, 0, 1, 0]),
            znp(subsystem::SYS, sys::OSAL_NV_WRITE, &[0x8F, 0, 0, 1, 1]),
        ] {
            assert!(passes(NcpKind::Znp, false, &frame).await);
        }
    }
}
