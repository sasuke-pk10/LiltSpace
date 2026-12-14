# Security & Code Signing Policy / セキュリティ・コード署名ポリシー

## Supported Versions / サポート対象バージョン

| Version | Supported |
| --- | --- |
| Latest `0.x` release | Yes |
| Older releases | No |

## Reporting a Vulnerability / 脆弱性の報告方法

If you discover a security vulnerability in **LiltSpace**, please avoid disclosing it publicly before a fix is available.

- **Preferred:** Use GitHub's **Private Vulnerability Reporting** (Security tab → *Report a vulnerability*) at https://github.com/sasuke-pk10/LiltSpace/security.
- **Alternative:** If Private Vulnerability Reporting is not enabled yet, open an issue at https://github.com/sasuke-pk10/LiltSpace/issues with a non-sensitive summary and request a private contact channel.

We aim to acknowledge reports within 7 days and release a fix as promptly as possible.

---

## Build & Distribution Integrity / ビルド・配布の安全性

- **Transparent CI/CD Builds:** Official releases (`.msi` and portable `.exe`) are built directly from this public repository via GitHub Actions (`.github/workflows/release.yml`).
- **SHA-256 Verification:** Every official MSI release is accompanied by a `.sha256` checksum file. LiltSpace's built-in updater verifies the downloaded MSI's SHA-256 hash against the published checksum and restricts downloads strictly to official GitHub release hosts over HTTPS.
- **Least-Privilege Installation:** LiltSpace uses a Per-User MSI installer (`%LOCALAPPDATA%\Programs\LiltSpace`) that requires no administrator privileges (no UAC elevation).

---

## Code Signing Policy / コード署名ポリシー

This policy describes how official binaries of **LiltSpace** are built and signed when code signing is enabled (including open-source code signing via **SignPath Foundation** / **SignPath.io**):

- **Signed Artifacts:** Official Windows x64 release binaries produced by `.github/workflows/release.yml` — specifically `LiltSpace.exe` and `LiltSpace-v<version>-win-x64.msi`.
- **Team Roles:** Repository administration, code review, release tagging, and signing approval are restricted to the project maintainer (`sasuke-pk10`).
- **Automated Builds Only:** Only binaries built transparently from tagged commits in this official public repository via GitHub Actions are submitted for release signing. Manually built binaries from local developer machines are never submitted for official signing.
- **Privacy Guarantee:** This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it, except for the transparent, opt-out-capable GitHub Releases update check documented in [PRIVACY.md](PRIVACY.md).
- **Open Source License:** All source code included in signed builds is open source under the [MIT License](LICENSE) with no proprietary or commercially dual-licensed components.
- **Attribution:** Once open-source code signing is enabled, official release notes and documentation will include: *"Free code signing provided by SignPath.io, certificate by SignPath Foundation."*
