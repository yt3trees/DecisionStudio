# Update release signing

## 初回の公開手順

1. 専用の RSA 秘密鍵を安全な場所で作成し、リポジトリの Settings → Secrets and variables → Actions に `DECISION_UPDATE_PRIVATE_KEY` として PEM 全文を登録します。鍵はリポジトリに置かず、安全な場所にバックアップしてください。
2. `main` に push すると Latest、`v1.2.3` のようなタグを push すると Stable が公開されます。ZIP、`update.json`、`update.json.sig` の 3 点を確認してください。署名対象は更新マニフェストです。Windows の実行ファイル署名は別途必要に応じて行ってください。
3. 初回の署名付き ZIP を書き込み可能なフォルダに展開します。既存データを移す場合はバックアップを取り、サンプルで利用者の定義を上書きしないようにしてください。次の公開後に「ヘルプ → 更新」で確認できます。

新旧の比較には両チャンネル共通の GitHub Actions の実行番号を使います。チャンネルを切り替えても、より大きな番号の版が公開されるまで更新しません。過去のコミットに新しいタグを付ける場合も実行番号が増えることに注意してください。更新エラーは `%TEMP%\DecisionStudio-updater.log` に記録されます。復元に失敗した場合はログに記載された退避先を確認してください。

## Signing and distribution

Release builds use an RSA private key held only in the GitHub Actions secret `DECISION_UPDATE_PRIVATE_KEY`. Generate a dedicated RSA key of at least 2048 bits (for example with `openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072`), store the PEM securely, and add its complete contents as the repository secret. Never commit the private key. Back it up securely: changing the key prevents existing installations from trusting releases signed by the replacement key. Plan a separately trusted migration before rotating it.

The workflow derives the public key from that secret and embeds it in `UpdateBuild.json` while building. It signs the exact UTF-8 bytes of `update.json` using RSA SHA-256 PKCS#1 v1.5. The detached `update.json.sig` is binary. The manifest names `DecisionStudio-win-x64.zip`, includes its SHA-256 hash and the same version, channel, commit and build number as the application. Stable versions come from `vX.Y.Z` tags; main builds display `Latest #<run number>` and use the GitHub run number for ordering within the `latest` channel.

Main and numeric version tags produce signed releases when the secret is configured. Without it, main and `v*` tags still publish an unsigned ZIP, with automatic updates disabled. Non-numeric `v*` tags also publish unsigned ZIPs and do not become the latest stable release. To avoid mixing an unsigned ZIP with stale signed metadata, an unsigned upload fails if the existing release contains either update manifest asset. A manually dispatched build from another branch is available only as a workflow artifact. Main builds update the `latest` prerelease. Protect release tags and the signing secret with appropriate repository controls.

The ZIP also serves fresh installations and contains sample profiles, pipelines and sample data. The updater preserves user data: it replaces only the executables, `wwwroot`, `runtimes` and `docs`.

Samples reach existing installations inside `DecisionStudio.exe`. The Prepare phase packs `samples`, `pipelines` and `profiles` from the commit into `Samples.zip`, together with the git blob ids of every past version, so the workflow checks out the full history. Once the updated window has started successfully, the app adds samples the installation has never had and replaces those that still match a past version. Edited samples and user files are left alone, and deleted samples stay deleted: the samples already delivered are recorded in `history/samples.json`. Failures are written to `%TEMP%\DecisionStudio-updater.log` and retried at the next start.
Review the release payload and verify the manifest, signature, channel, build identity, and archive hash before publishing.

## Mac signing and notarization

Configure the following five GitHub Actions secrets to have CI sign the macOS builds with Developer ID and notarize the DMGs:

- `MAC_CERTIFICATE_P12`: Base64-encoded Developer ID Application certificate (`.p12` containing the private key)
- `MAC_CERTIFICATE_PASSWORD`: Password for the `.p12` archive
- `APPLE_ID`, `APPLE_TEAM_ID`, `APPLE_APP_PASSWORD`: Apple ID, Team ID, and app-specific password used by `xcrun notarytool`

`scripts/publish-mac.sh` validates the notarization credentials before building: if any of `APPLE_ID`, `APPLE_TEAM_ID`, or `APPLE_APP_PASSWORD` is set, all three must be non-empty and `MAC_SIGN_IDENTITY` must be configured (not ad hoc). Likewise, CI fails fast if only one of `MAC_CERTIFICATE_P12` and `MAC_CERTIFICATE_PASSWORD` is set. When none of these secrets are configured, the build falls back to ad-hoc signing, and users must use **Open Anyway** in System Settings on first launch.

An Apple Developer Program membership (paid) is required to obtain a Developer ID certificate.

### Entitlements separation

`scripts/publish-mac.sh` signs the macOS bundle with separated entitlements:

- `mac/DecisionStudio.entitlements` (Swift shell app): hardened runtime only; no JIT, unsigned-memory, library-validation bypass, or `automation.apple-events` entitlements.
- `mac/DecisionStudio.dotnet.entitlements` (`Decision.Web`, `Decision.Mcp`, `Decision.Cli`): `allow-jit`, `allow-unsigned-executable-memory`, and `disable-library-validation` (kept only on the .NET executables pending real-hardware macOS verification with Copilot SDK, SkiaSharp, and PDFium).
- Native libraries (`.dylib` / `.so`): signed with hardened runtime only and no app entitlements.

## Mac の署名と公証

次の Secrets を登録すると、CI が Developer ID で署名し、公証まで行います。登録しない場合は簡易署名 (ad hoc) になり、利用者は初回に「このまま開く」の操作が必要です。

- `MAC_CERTIFICATE_P12`: Developer ID Application 証明書 (秘密鍵を含む .p12) を base64 にしたもの
- `MAC_CERTIFICATE_PASSWORD`: .p12 のパスワード
- `APPLE_ID`、`APPLE_TEAM_ID`、`APPLE_APP_PASSWORD`: 公証に使う Apple ID、チーム ID、App 用パスワード

証明書の作成には Apple Developer Program への登録 (有料) が必要です。

### Entitlements の分離

`scripts/publish-mac.sh` では対象ごとに entitlements を分けて署名します。

- `mac/DecisionStudio.entitlements` (Swift シェル本体): Hardened Runtime のみ。JIT・未署名実行メモリ・ライブラリ検証無効化・`automation.apple-events` は付与しません。
- `mac/DecisionStudio.dotnet.entitlements` (`Decision.Web` / `Decision.Mcp` / `Decision.Cli`): `allow-jit`、`allow-unsigned-executable-memory`、`disable-library-validation` のみ（`disable-library-validation` は Copilot SDK・SkiaSharp・PDFium の Mac 実機検証が完了するまで .NET 実行ファイルだけに限定して保持）。
- ネイティブライブラリ (`.dylib` / `.so`): Hardened Runtime のみで、アプリ用の entitlements は付与しません。
