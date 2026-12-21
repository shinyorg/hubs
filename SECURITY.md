# Security

## Reporting a problem

Please don't open a public issue for a security problem. Report it privately through GitHub:
[Security → Report a vulnerability](https://github.com/shinyorg/hubs/security/advisories/new).

Say which package, version and transport it affects, what an attacker needs (to be on the same network, in radio range,
paired, connected), and how to reproduce it. A failing test or a small app helps most.

## What to expect of the library

What each setting protects against, and what it doesn't, is on the docs site:
<https://shinylib.net/universalhubs/security/>. In short: a hub is open to anyone who can reach it unless the app guards it,
and neither HTTP on a local network nor Bluetooth is encrypted unless the app sets that up, with TLS or by pairing the devices.
