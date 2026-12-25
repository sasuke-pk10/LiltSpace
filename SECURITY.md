# Security & Code Signing Policy / セキュリティ・コード署名ポリシー

## Supported Versions / サポート対象バージョン

| Version | Supported |
| --- | --- |
| Latest version on Microsoft Store | Yes |
| Older versions | No |

## Reporting a Vulnerability / 脆弱性の報告方法

If you discover a security vulnerability in **LiltSpace**, please avoid disclosing it publicly before a fix is available.

- **Preferred:** Use GitHub's **Private Vulnerability Reporting** (Security tab → *Report a vulnerability*) at https://github.com/sasuke-pk10/LiltSpace/security.
- **Alternative:** If Private Vulnerability Reporting is not enabled yet, open an issue at https://github.com/sasuke-pk10/LiltSpace/issues with a non-sensitive summary and request a private contact channel.

We aim to acknowledge reports within 7 days and release a fix as promptly as possible.

---

## Build & Distribution Integrity / ビルド・配布の安全性

- **Official Distribution:** LiltSpace is distributed through the [Microsoft Store](https://apps.microsoft.com/detail/9PHB5M974535). The Store delivers and updates the app.
- **CI/CD Builds:** Store packages are built from this repository via GitHub Actions (`.github/workflows/store-msix.yml`).
- **Least-Privilege Installation:** Installing LiltSpace requires no administrator privileges (no UAC elevation).

---

## Code Signing Policy / コード署名ポリシー

- **Signed by Microsoft:** After certification, Microsoft signs the package delivered through the Microsoft Store.
- **Team Roles:** Repository administration, code review, and Store submission are restricted to the project maintainer (`sasuke-pk10`).
- **Automated Builds Only:** Only packages built by GitHub Actions are submitted to the Microsoft Store.
- **Privacy Guarantee:** This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it, except for the transparent, opt-out-capable update check documented in [PRIVACY.md](PRIVACY.md).
