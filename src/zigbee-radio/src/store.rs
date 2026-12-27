use std::path::{Path, PathBuf};

const DEVICES: &str = "devices.json";
const PREVIOUS: &str = "devices.previous.json";

pub fn prepare(directory: &Path) -> Result<PathBuf, String> {
    let devices = directory.join(DEVICES);
    let previous = directory.join(PREVIOUS);
    match std::fs::metadata(&devices) {
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(devices),
        Err(error) => Err(format!("The device list {} cannot be read: {error}", devices.display())),
        Ok(found) if found.len() == 0 => Err(format!(
            "The device list {} is empty. Copy {} over it to restore the list from the last start, or delete it to start with an empty one.",
            devices.display(),
            previous.display()
        )),
        Ok(_) => std::fs::copy(&devices, &previous)
            .map(|_| devices)
            .map_err(|error| format!("The device list cannot be copied to {}: {error}", previous.display())),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    struct Folder(PathBuf);

    impl Folder {
        fn new(name: &str) -> Folder {
            let path =
                std::env::temp_dir().join(format!("zigbee-radio-{name}-{}", std::process::id()));
            std::fs::create_dir_all(&path).unwrap();
            Folder(path)
        }
    }

    impl Drop for Folder {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    #[test]
    fn an_emptied_device_list_stops_the_start_and_keeps_the_last_good_copy() {
        let folder = Folder::new("emptied");
        std::fs::write(folder.0.join(DEVICES), "known devices").unwrap();
        prepare(&folder.0).unwrap();
        std::fs::write(folder.0.join(DEVICES), "").unwrap();

        assert!(prepare(&folder.0).unwrap_err().contains(PREVIOUS));
        assert_eq!(
            std::fs::read_to_string(folder.0.join(PREVIOUS)).unwrap(),
            "known devices"
        );
    }

    #[test]
    fn a_first_start_needs_no_device_list() {
        let folder = Folder::new("first");
        assert!(prepare(&folder.0).is_ok());
    }
}
