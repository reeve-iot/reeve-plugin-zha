# Third-party notices

This project is under the MIT licence in [LICENSE](LICENSE).

| Artefact | Notices |
|---|---|
| Adapter image | `/app/THIRD-PARTY-NOTICES.md`: the NuGet packages. `/opt/zigbee-radio/THIRD-PARTY-NOTICES.md`: the Rust packages in `zigbee-radio`, with version, licence, source and texts. `/opt/zigbee-radio/RUST-STANDARD-LIBRARY.html`: the Rust standard library. `/usr/share/doc/reeve/OS-PACKAGES.md`: every operating system package, with its licence and a written offer for the source code; it includes `musl`, which `zigbee-radio` also contains. |
| Plugin | The licence of the Tuya models, inside `Reeve.Adapters.Zha.Contracts.dll`. Everything else is this project's and Reeve's. |

The notices are written while the artefacts are built, so they describe exactly what is shipped:

- [ThirdPartyNotices.targets](tools/third-party-notices/ThirdPartyNotices.targets) for NuGet,
- [cargo-notices.py](tools/third-party-notices/cargo-notices.py) for Rust, from `Cargo.lock` and the target platform,
- [os-packages.sh](tools/third-party-notices/os-packages.sh) for Alpine.

Each fails when a package states no licence or carries no text. The Rust generator also refuses every licence outside a
list of permitted ones, so a package that is only available under the GPL cannot be shipped.

Of the Rust packages, `serialport` is under the Mozilla Public License 2.0. It is used unmodified; its source code is at
the address in the notices. A changed version of its files would have to be published under that licence.

The Zigbee library `zigbee-host` and its companions are under the MIT licence. Their authors state that no code was
copied from another project.

The facts in [tuya-models.json](src/Reeve.Adapters.Zha.Contracts/tuya-models.json) come from
[zigbee-herdsman-converters](https://github.com/Koenkk/zigbee-herdsman-converters), copyright 2018 Koen Kanters, under the
MIT licence. The file names the version and the definition behind each entry and carries the licence text, which is thus
embedded in the plugin and in the adapter.

`libstdc++` and `libgcc` are under the GPL 3.0 with the GCC Runtime Library Exception 3.1, which permits their use by
programs under any licence. Several other operating system packages, among them `busybox` and `apk-tools`, are under the
GPL. They are separate programs and libraries, are shipped unmodified and are not linked into this project's code.
