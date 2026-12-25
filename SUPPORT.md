# Support / サポート

Thank you for using **LiltSpace**!  
If you encounter a problem, have a question, or want to suggest an improvement, please use the resources below.

## Contact & Issue Tracker / お問い合わせ・不具合報告

- **Bug Reports & Feature Requests:** https://github.com/sasuke-pk10/LiltSpace/issues
- **Download / 入手先 (Microsoft Store):** https://apps.microsoft.com/detail/9PHB5M974535
- **Privacy Policy:** [PRIVACY.md](PRIVACY.md)
- **Security Policy:** [SECURITY.md](SECURITY.md)

When reporting a bug, please include:
1. Windows version (e.g., Windows 11 24H2) and monitor / DPI setup
2. LiltSpace version (visible in the tray icon tooltip or via `LiltSpace.exe --version`)
3. Steps to reproduce the issue
4. Relevant excerpts from `%LOCALAPPDATA%\LiltSpace\log.txt` (please check that no sensitive information is included before posting)

---

## Troubleshooting / よくあるトラブルと対処法

### A window disappeared after a crash or unexpected exit / クラッシュ後にウィンドウが見当たらない
LiltSpace includes an automatic watchdog that restores hidden or parked windows if the app exits unexpectedly. If any window still remains hidden:
1. Right-click the LiltSpace tray icon and select **「すべてのウィンドウを戻す」** (*Restore all windows*), OR
2. Run the emergency restore command from PowerShell or Command Prompt:
   ```powershell
   & "$env:LOCALAPPDATA\Programs\LiltSpace\LiltSpace.exe" --restore
   ```

### How to completely uninstall / 完全アンインストール手順
1. Open **Windows Settings → Apps → Installed apps**, find **LiltSpace**, and choose **Uninstall** (this safely restores all windows, stops LiltSpace, and removes the executable, Start Menu shortcut, and auto-start registry entry).
2. *(Optional)* To also remove your personal settings and logs, delete `%LOCALAPPDATA%\LiltSpace\`.

### How to disable automatic update checks / 自動更新チェックを無効にしたい
Open `%LOCALAPPDATA%\LiltSpace\settings.json` and set:
```json
"auto_update": {
  "enabled": false
}
```
Then restart LiltSpace.
