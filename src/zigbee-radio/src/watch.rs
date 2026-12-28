use std::fmt::Display;
use std::future::Future;
use std::time::Duration;

use tokio::time::{sleep, timeout};

const INTERVAL: Duration = Duration::from_secs(60);
const ANSWER: Duration = Duration::from_secs(20);

const VARIABLE: &str = "ZIGBEE_WATCH_SECONDS";

pub fn interval() -> Result<Duration, String> {
    std::env::var(VARIABLE).map_or(Ok(INTERVAL), |seconds| parsed(&seconds))
}

fn parsed(seconds: &str) -> Result<Duration, String> {
    match seconds.parse() {
        Ok(seconds) if seconds > 0 => Ok(Duration::from_secs(seconds)),
        _ => Err(format!(
            "{VARIABLE} must be a whole number of seconds above zero."
        )),
    }
}

pub async fn until_silent<F, E>(interval: Duration, mut ask: impl FnMut() -> F) -> String
where
    F: Future<Output = Result<(), E>>,
    E: Display,
{
    loop {
        sleep(interval).await;
        match timeout(ANSWER, ask()).await {
            Ok(Ok(())) => {}
            Ok(Err(error)) => return error.to_string(),
            Err(_) => return format!("no answer within {} s", ANSWER.as_secs()),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::Cell;
    use std::future::pending;

    #[test]
    fn a_watch_without_a_pause_is_refused() {
        assert_eq!(parsed("5"), Ok(Duration::from_secs(5)));
        for refused in ["0", "-1", "", "a minute"] {
            assert!(parsed(refused).is_err());
        }
    }

    #[tokio::test(start_paused = true)]
    async fn a_coordinator_that_falls_silent_is_noticed() {
        let asked = Cell::new(0);
        let reason = until_silent(INTERVAL, || {
            asked.set(asked.get() + 1);
            let answers = asked.get() < 3;
            async move {
                if !answers {
                    pending::<()>().await;
                }
                Ok::<(), String>(())
            }
        })
        .await;
        assert_eq!(asked.get(), 3);
        assert!(reason.contains("no answer"), "{reason}");
    }

    #[tokio::test(start_paused = true)]
    async fn an_error_of_the_coordinator_ends_the_watch() {
        let reason = until_silent(INTERVAL, || async { Err::<(), _>("link down") }).await;
        assert_eq!(reason, "link down");
    }
}
