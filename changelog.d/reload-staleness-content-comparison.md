---
category: Fixed
---

- **Fixed:** A workspace reload no longer reports fresh when a watched file changed while the reload was reading it and the writer preserved or restored the file's write time (for example `File.Copy`, or an edit that was reverted). The reload now compares each file flagged during the load with the content, write time and file-system change time it had before the load. On a file system without a change time (FAT/exFAT, some network mounts), an edit that is reverted byte for byte with its write time within one load is still not detected.
