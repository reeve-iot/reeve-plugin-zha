# Third-party notices

This project is under the MIT licence in [LICENSE](LICENSE).

| Artefact | Notices |
|---|---|
| Adapter image | `/app/THIRD-PARTY-NOTICES.md`: the NuGet packages. `/opt/zigbee-radio/THIRD-PARTY-NOTICES.md`: the Rust packages in `zigbee-radio`, with version, licence, source and texts. `/opt/zigbee-radio/RUST-STANDARD-LIBRARY.html`: the Rust standard library. `/usr/share/doc/reeve/OS-PACKAGES.md`: every operating system package, with its licence and a written offer for the source code; it includes `musl`, which `zigbee-radio` also contains. |
| Plugin | None. It holds only this project's and Reeve's assemblies. |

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

Several operating system packages, among them `busybox`, `apk-tools`, `libstdc++` and `libgcc`, are under the GPL or
LGPL. They are separate programs and libraries, are shipped unmodified and are not linked into this project's code.
