**한국어** · [日本語](#日本語)

> **미리보기입니다.** VRChat 또는 Unity와 관계없는 비공식 도구입니다.

### 설치
- **VCC 또는 Haetae 패키지 매니저**: 저장소 `https://haetae.rerac.dev/index.json`을 추가한 뒤 프로젝트에 **Project Haetae**를 추가합니다.
- **zip으로**: `{ZIP}`을 받아 프로젝트의 `Packages/dev.rerac.haetae` 폴더에 풉니다.

### 받은 파일 확인하기
이 zip은 GitHub Actions가 이 저장소의 공개된 소스로 만들었습니다.
```powershell
gh attestation verify {ZIP} -R Project-Haetae/core
(Get-FileHash {ZIP}).Hash   # {SHA256}
```
이 저장소와 `haetae.rerac.dev`가 아닌 곳에서 받은 Haetae는 쓰지 마세요.

---

### 日本語

> **プレビュー版です。** VRChat および Unity とは関係のない非公式ツールです。

#### インストール
- **VCC または Haetae パッケージマネージャー**: リポジトリ `https://haetae.rerac.dev/index.json` を追加してから、プロジェクトに **Project Haetae** を追加します。
- **zip で**: `{ZIP}` をダウンロードし、プロジェクトの `Packages/dev.rerac.haetae` フォルダーに展開します。

#### ダウンロードしたファイルの確認
この zip は GitHub Actions がこのリポジトリの公開ソースから作成したものです。
```powershell
gh attestation verify {ZIP} -R Project-Haetae/core
(Get-FileHash {ZIP}).Hash   # {SHA256}
```
このリポジトリと `haetae.rerac.dev` 以外から入手した Haetae は使わないでください。
