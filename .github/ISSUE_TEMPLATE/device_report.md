---
name: Device support report
about: Flashed (or tried to flash) on a device that is not in the verified list yet
title: 'Device report: <model / codename>'
labels: device-support
assignees: ''
---

**Device** (model / codename):
**Is it A/B (seamless updates)?** (`fastboot getvar current-slot` answers `a` or `b`):
**Bootloader**: unlocked / locked
**What you flashed** (recovery / ROM / root image — names are enough):
**Result**: worked end-to-end / worked with a workaround / failed

**Details**
What worked, what didn't, and any workaround you found (mode quirks, missing partitions, different patch targets…). Honest failures are just as valuable as successes — they grow the tool's plain-language error map.

**Log excerpt** (optional but very useful)

```
(paste here)
```
