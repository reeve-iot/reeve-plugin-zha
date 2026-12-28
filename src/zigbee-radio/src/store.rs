use std::io::ErrorKind;
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};
use zigbee_host::store::{load, write_atomic};

use crate::problem::Problem;

const DEVICES: &str = "devices.json";
const PREVIOUS: &str = "devices.previous.json";
const NETWORK: &str = "network.json";

#[derive(Clone, Copy, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
enum State {
    Replacing,
    Forming,
    Formed,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Network {
    extended_pan_id: String,
    state: State,
    retired: Vec<String>,
    #[serde(default)]
    highest_frame_counter: u32,
}

pub struct Store {
    directory: PathBuf,
    identity: String,
    network: Option<Network>,
    known_devices: usize,
}

impl Store {
    pub fn open(directory: &Path, identity: &str) -> Result<Store, Problem> {
        remove_unfinished_writes(directory);
        let network = read_network(&directory.join(NETWORK))?;
        if network
            .as_ref()
            .is_some_and(|network| network.state == State::Replacing)
        {
            forget_devices(directory)?;
        }
        let known_devices = check_devices(directory)?;
        Ok(Store {
            directory: directory.into(),
            identity: identity.into(),
            network,
            known_devices,
        })
    }

    pub fn devices(&self) -> PathBuf {
        self.directory.join(DEVICES)
    }

    pub fn known_devices(&self) -> usize {
        self.known_devices
    }

    pub fn may_form(&self) -> Result<bool, Problem> {
        match &self.network {
            None => Ok(self.known_devices == 0),
            Some(network) if network.retired.contains(&self.identity) => Err(Problem::RetiredKey),
            Some(network) if network.state != State::Formed && self.known_devices == 0 => Ok(true),
            Some(network) if network.extended_pan_id == self.identity => Ok(false),
            Some(_) => Err(Problem::OtherKey),
        }
    }

    pub fn begin(&mut self) -> Result<(), Problem> {
        self.write(State::Forming, self.retired(), 0)
    }

    pub fn finish(&mut self) -> Result<(), Problem> {
        self.write(State::Formed, self.retired(), self.highest_frame_counter())
    }

    pub fn highest_frame_counter(&self) -> u32 {
        self.network
            .as_ref()
            .map_or(0, |network| network.highest_frame_counter)
    }

    pub fn is_behind(&self, frame_counter: u32) -> bool {
        frame_counter < self.highest_frame_counter()
    }

    pub fn counted(&mut self, frame_counter: u32) -> Result<(), Problem> {
        if frame_counter <= self.highest_frame_counter() {
            return Ok(());
        }
        self.write(State::Formed, self.retired(), frame_counter)
    }

    pub fn check_replacement(&self) -> Result<(), Problem> {
        match &self.network {
            None if self.known_devices > 0 => Err(Problem::Storage(format!(
                "{NETWORK} is missing, so the former network key is not known. Remove the volume of the adapter and enter a new network key."
            ))),
            Some(network)
                if network.extended_pan_id == self.identity
                    || network.retired.contains(&self.identity) =>
            {
                Err(Problem::RetiredKey)
            }
            _ => Ok(()),
        }
    }

    pub fn replace(&mut self) -> Result<(), Problem> {
        self.check_replacement()?;
        let mut retired = self.retired();
        if let Some(network) = &self.network {
            retired.push(network.extended_pan_id.clone());
        }
        self.write(State::Replacing, retired, 0)?;
        forget_devices(&self.directory)?;
        self.known_devices = 0;
        self.write(State::Forming, self.retired(), 0)
    }

    fn retired(&self) -> Vec<String> {
        self.network
            .as_ref()
            .map(|network| network.retired.clone())
            .unwrap_or_default()
    }

    fn write(
        &mut self,
        state: State,
        retired: Vec<String>,
        highest_frame_counter: u32,
    ) -> Result<(), Problem> {
        let network = Network {
            extended_pan_id: self.identity.clone(),
            state,
            retired,
            highest_frame_counter,
        };
        if self.network.as_ref() != Some(&network) {
            let text = serde_json::to_vec(&network)
                .map_err(|error| Problem::Storage(error.to_string()))?;
            write_atomic(&self.directory.join(NETWORK), &text).map_err(|error| {
                Problem::Storage(format!("{NETWORK} cannot be written: {error}"))
            })?;
            self.network = Some(network);
        }
        Ok(())
    }
}

fn forget_devices(directory: &Path) -> Result<(), Problem> {
    for name in [DEVICES, PREVIOUS] {
        match std::fs::remove_file(directory.join(name)) {
            Err(error) if error.kind() != ErrorKind::NotFound => {
                return Err(Problem::Storage(format!(
                    "{name} cannot be removed: {error}"
                )))
            }
            _ => {}
        }
    }
    Ok(())
}

fn remove_unfinished_writes(directory: &Path) {
    let unfinished = std::fs::read_dir(directory)
        .into_iter()
        .flatten()
        .flatten()
        .filter(|entry| {
            let name = entry.file_name();
            let name = name.to_string_lossy();
            name.ends_with(".tmp")
                && [DEVICES, PREVIOUS, NETWORK]
                    .iter()
                    .any(|file| name.starts_with(&format!(".{file}.")))
        });
    for entry in unfinished {
        if let Err(error) = std::fs::remove_file(entry.path()) {
            tracing::warn!(%error, "an unfinished file cannot be removed");
        }
    }
}

fn read_network(path: &Path) -> Result<Option<Network>, Problem> {
    let text = match std::fs::read(path) {
        Err(error) if error.kind() == ErrorKind::NotFound => return Ok(None),
        Err(error) => {
            return Err(Problem::Storage(format!(
                "{NETWORK} cannot be read: {error}"
            )))
        }
        Ok(text) => text,
    };
    serde_json::from_slice(&text).map(Some).map_err(|error| {
        Problem::Storage(format!(
            "{NETWORK} is damaged: {error}. Restore it from a copy of the volume."
        ))
    })
}

fn check_devices(directory: &Path) -> Result<usize, Problem> {
    let devices = directory.join(DEVICES);
    let known = load(&devices).map_err(|error| {
        Problem::Storage(format!(
            "{error}. Copy {PREVIOUS} over {DEVICES} to restore the list from the last start."
        ))
    })?;
    if !devices.exists() {
        return if directory.join(PREVIOUS).exists() {
            Err(Problem::Storage(format!(
                "{DEVICES} is missing. Copy {PREVIOUS} to {DEVICES} to restore the list from the last start."
            )))
        } else {
            Ok(0)
        };
    }
    let copied =
        std::fs::read(&devices).and_then(|text| write_atomic(&directory.join(PREVIOUS), &text));
    if let Err(error) = copied {
        tracing::warn!(%error, "{PREVIOUS} cannot be written; the older copy stays");
    }
    Ok(known.len())
}

#[cfg(test)]
mod tests {
    use super::*;

    const ONE_DEVICE: &str = r#"{"version":1,"devices":[{"ieee":"00158d0000000001","nwk":6657}]}"#;

    struct Folder(PathBuf);

    impl Folder {
        fn new(name: &str) -> Folder {
            let path =
                std::env::temp_dir().join(format!("zigbee-radio-{name}-{}", std::process::id()));
            std::fs::create_dir_all(&path).unwrap();
            Folder(path)
        }

        fn put(&self, name: &str, text: &str) {
            std::fs::write(self.0.join(name), text).unwrap();
        }

        fn open(&self, identity: &str) -> Store {
            Store::open(&self.0, identity).unwrap()
        }
    }

    impl Drop for Folder {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    #[test]
    fn only_a_store_without_a_network_may_form_one() {
        let folder = Folder::new("first");
        let mut store = folder.open("a");
        assert!(matches!(store.may_form(), Ok(true)));
        store.begin().unwrap();
        assert!(
            matches!(folder.open("a").may_form(), Ok(true)),
            "the first forming was cut off"
        );
        store.finish().unwrap();
        assert!(matches!(folder.open("a").may_form(), Ok(false)));
        assert!(matches!(
            folder.open("b").may_form(),
            Err(Problem::OtherKey)
        ));
    }

    #[test]
    fn known_devices_forbid_forming_whatever_else_is_missing() {
        let folder = Folder::new("devices");
        folder.put(DEVICES, ONE_DEVICE);
        assert!(matches!(folder.open("a").may_form(), Ok(false)));
        assert!(folder.open("a").check_replacement().is_err());
        folder
            .open("a")
            .write(State::Forming, Vec::new(), 0)
            .unwrap();
        assert!(matches!(folder.open("a").may_form(), Ok(false)));
        std::fs::remove_file(folder.0.join(DEVICES)).unwrap();
        std::fs::remove_file(folder.0.join(NETWORK)).unwrap();
        assert!(
            matches!(Store::open(&folder.0, "a"), Err(Problem::Storage(text)) if text.contains(PREVIOUS))
        );
    }

    #[test]
    fn damaged_files_stop_the_start_and_keep_the_last_good_copy() {
        let folder = Folder::new("damaged");
        folder.put(DEVICES, ONE_DEVICE);
        folder.open("a");
        for damaged in ["", "{", r#"{"version":2,"devices":[]}"#] {
            folder.put(DEVICES, damaged);
            assert!(
                matches!(Store::open(&folder.0, "a"), Err(Problem::Storage(text)) if text.contains(PREVIOUS))
            );
        }
        assert_eq!(
            std::fs::read_to_string(folder.0.join(PREVIOUS)).unwrap(),
            ONE_DEVICE
        );
        folder.put(DEVICES, ONE_DEVICE);
        for damaged in ["", "{", "{}"] {
            folder.put(NETWORK, damaged);
            assert!(matches!(
                Store::open(&folder.0, "a"),
                Err(Problem::Storage(_))
            ));
        }
    }

    #[test]
    fn a_copy_that_cannot_be_written_does_not_stop_the_network() {
        let folder = Folder::new("full");
        folder.put(DEVICES, ONE_DEVICE);
        std::fs::create_dir_all(folder.0.join(PREVIOUS)).unwrap();
        assert_eq!(folder.open("a").known_devices(), 1);
    }

    #[test]
    fn the_highest_frame_counter_is_kept_and_begins_again_with_a_new_network() {
        let folder = Folder::new("counter");
        let mut store = folder.open("a");
        store.counted(500).unwrap();
        store.counted(400).unwrap();
        assert_eq!(folder.open("a").highest_frame_counter(), 500);
        folder.open("b").replace().unwrap();
        assert_eq!(folder.open("b").highest_frame_counter(), 0);
    }

    #[test]
    fn a_replacement_that_was_cut_off_is_completed_at_the_next_start() {
        let folder = Folder::new("cut-off");
        folder.open("a").finish().unwrap();
        folder.put(DEVICES, ONE_DEVICE);
        folder
            .open("b")
            .write(State::Replacing, vec!["a".into()], 0)
            .unwrap();
        let mut second = folder.open("b");
        assert_eq!(second.known_devices(), 0);
        assert!(matches!(second.may_form(), Ok(true)));
        second.begin().unwrap();
        folder.put(DEVICES, ONE_DEVICE);
        assert_eq!(folder.open("b").known_devices(), 1);
        assert!(matches!(
            folder.open("a").may_form(),
            Err(Problem::RetiredKey)
        ));
    }

    #[test]
    fn unfinished_writes_are_removed_and_nothing_else() {
        let folder = Folder::new("unfinished");
        folder.put(DEVICES, ONE_DEVICE);
        folder.put(".devices.json.12.3.tmp", "{");
        folder.put(".network.json.12.4.tmp", "{");
        folder.put("traits.json", "{}");
        folder.put("own.tmp", "");
        folder.open("a");
        let mut left: Vec<_> = std::fs::read_dir(&folder.0)
            .unwrap()
            .map(|entry| entry.unwrap().file_name().into_string().unwrap())
            .collect();
        left.sort();
        assert_eq!(left, [DEVICES, PREVIOUS, "own.tmp", "traits.json"]);
    }

    #[test]
    fn a_new_network_needs_a_key_that_was_never_used_and_begins_without_devices() {
        let folder = Folder::new("replaced");
        folder.open("a").finish().unwrap();
        folder.put(DEVICES, ONE_DEVICE);
        assert!(matches!(
            folder.open("a").replace(),
            Err(Problem::RetiredKey)
        ));
        folder.open("b").replace().unwrap();
        let mut second = folder.open("b");
        assert_eq!(second.known_devices(), 0);
        assert!(matches!(second.may_form(), Ok(true)));
        second.finish().unwrap();
        assert!(matches!(
            folder.open("a").may_form(),
            Err(Problem::RetiredKey)
        ));
        assert!(folder.open("a").replace().is_err());
    }
}
