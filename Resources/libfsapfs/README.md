# libfsapfs for Windows x64

This directory contains the native Windows x64 reader from
[libyal/libfsapfs](https://github.com/libyal/libfsapfs), release
`libfsapfs-experimental-20261030`.

`libfsapfs` is experimental and licensed under LGPL-3.0-or-later. The original
source archive, the custom bridge source, and the applicable licenses are kept
under `source` and this directory.

Supported by the upstream reader:

- APFS version 2, read-only
- decmpfs compression variants supported by libfsapfs
- encrypted volumes when credentials are supported by the caller
- extended attributes

Not currently supported by upstream:

- APFS version 1
- Fusion Drive
- snapshots
- T2 encryption

The application currently opens read-only APFS containers and volumes. Encrypted
volumes are detected and shown as locked; credential input is not implemented
yet.
