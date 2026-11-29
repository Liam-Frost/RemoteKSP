# Changelog

All notable changes to this project are documented here.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the
project uses [Semantic Versioning](https://semver.org/).

The release workflow publishes the section whose heading matches the pushed tag
as the GitHub Release notes, so every release needs a `## [x.y.z] - YYYY-MM-DD`
section here before it is tagged.

## [Unreleased]

### Fixed
- Pairing failures no longer disappear: the add-server dialog keeps the result on screen
  until you change the address or try again, and the button becomes **Try again**.
  Closing the dialog cancels pairing, so a request approved later is not registered.
- The client checks that the address really is a RemoteKSP server before pairing. A port
  taken by another program (for example a web page) is reported as "Not a RemoteKSP
  server" with what answered, instead of failing silently.

### Changed
- Server errors are reported by cause (name not found, connection refused, no response,
  secure connection failed, not RemoteKSP, credentials rejected, …) with what to check,
  in pairing, certificate updates and diagnostics. Technical details stay available but
  collapsed, and error dialogs no longer contain the raw response body.
- The client GUI connects to servers directly, ignoring system and `HTTPS_PROXY` proxy
  settings, the same way the KSP DLL does when signing. Pairing and diagnostics now
  test the same network path that signing uses.

## [2.2.1] - 2026-10-30

### Added
- Windows notification when a client asks to pair, shown to signed-in administrators even
  when the server GUI is closed. Clicking it opens the server on the **Pairing requests**
  page. Bursts of requests are merged into one notification, at most one every 30 seconds.

### Changed
- Until a language is picked under **Settings → Language**, the UI follows the Windows
  display language (Chinese Windows shows Chinese, anything else English) instead of
  always starting in English.

## [2.2.0] - 2026-10-30

The first public release.

### Added
- English user interface. Server and client can switch between English and
  Simplified Chinese under **Settings → Language** (default English; takes effect
  after a restart). The service writes its own messages in the language last used
  by the server GUI and answers each client in the client's language.
- Published as open source under the MIT License.
- `RemoteKSP.sln` covering every .NET project.
- GitHub Actions: CI on every push / pull request (native build, .NET build,
  security regression tests) and a release workflow that publishes both
  executables with `SHA256SUMS.txt` and build provenance attestations.
- English README (`README.md`) and Chinese README (`README.zh-CN.md`).
- `SECURITY.md` with the vulnerability reporting policy; protocol and data
  protection details in `docs/SECURITY_DESIGN.md`.
- `publish-all.ps1 -Test` runs the regression suite; every build writes `SHA256SUMS.txt`.

### Changed
- Built on .NET 10 (LTS); Microsoft.Extensions packages updated to 10.0.
  The executables stay self-contained, so no runtime install is needed.

[Unreleased]: https://github.com/Liam-Frost/RemoteKSP/compare/v2.2.1...HEAD
[2.2.1]: https://github.com/Liam-Frost/RemoteKSP/compare/v2.2.0...v2.2.1
[2.2.0]: https://github.com/Liam-Frost/RemoteKSP/releases/tag/v2.2.0
