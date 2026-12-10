# Security policy

SR Flasher writes partitions on a phone. A security problem here can damage
hardware or data, so please report it privately first.

## Report a problem

Use GitHub's private vulnerability reporting on this repository
(Security → Report a vulnerability). If that is not available, open a minimal
issue that asks for a private channel, and do not include exploit details.

Please include:

- the version from Help → About,
- the affected file or screen,
- what an attacker can do,
- the smallest steps to reproduce.

## In scope

- A downloaded update that is accepted without a checksum or signature.
- A package that is written to the wrong device, slot or partition.
- A command injection through a file name, serial or package field.
- A path traversal in archive extraction.
- A backup or log that leaks more than it should.

## Out of scope

- A phone that is already unlocked and physically accessible.
- Damage caused by flashing an image the user chose.
- A bootloader that ignores fastboot commands. That is a device issue.

## What to expect

You will get an acknowledgement, an assessment, and a fix or a clear reason
why the report is out of scope. Please give time for a fix before you publish.
