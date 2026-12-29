# macOS Bundled ReRNDIS Binaries

For GPL-2.0 clarity and repository cleanliness, the prebuilt `ReRNDISDaemon` and
`rerndisctl` binaries are **not** committed to Git.

- **End users**: download the prebuilt `ClashDualNet-v3.0.0-macOS-Universal.zip`
  from [GitHub Releases](https://github.com/DylanSu0102/ClashDualNet/releases/latest) —
  both binaries are already bundled inside the `.app`.
- **Building from source**: obtain `ReRNDISDaemon` and `rerndisctl` from
  [JellyBrick/ReRNDIS](https://github.com/JellyBrick/ReRNDIS) (GPL-2.0), place
  them in this directory (`macos/Payload/`), and run `macos/build.sh`.

See `LICENSE-ReRNDIS-GPLv2.txt` for licensing details.
