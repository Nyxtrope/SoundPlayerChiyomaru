# ネイティブの DLL

アプリと一緒に配布する、自前でビルドした DLL。ビルド済みのものをリポジトリに置いている（アプリのビルドに C のビルドを含めないため）。

## xiphcodecs.dll

Ogg Vorbis と Ogg Opus のデコードに使う（設計書 3.1、8.5）。xiph の公式のライブラリを静的にリンクし、使う関数だけを公開した 1 つの DLL。

| ライブラリ | 版 | コミット | 用途 |
|---|---|---|---|
| [libogg](https://github.com/xiph/ogg) | v1.3.6 | be05b13 | Ogg のページの読み書き |
| [libvorbis](https://github.com/xiph/vorbis) | v1.3.7 | 0657aee | Vorbis のデコード（libvorbis、libvorbisfile） |
| [libopus](https://github.com/xiph/opus) | v1.6.1 | 22244de | Opus のデコード |
| [opusfile](https://github.com/xiph/opusfile) | v0.12 | a55c164 | Ogg Opus のファイルの読み出し |

ライセンスは、どれも BSD の 3 条項（`THIRD-PARTY-NOTICES.txt` に全文がある）。

### 中身

- `xiphcodecs/xiphcodecs.def`: 公開する関数の一覧。C# から呼ぶのは `src/SoundPlayerChiyomaru.Core/Decoding/XiphNative.cs` にあるものだけ
- `xiphcodecs/xiphcodecs.c`: libvorbisfile の中継。`OggVorbis_File` は構造体の中身を呼び出し側で確保する作りなので、DLL の中で確保して、ポインターだけを渡す
- `win-x64/xiphcodecs.dll`: ビルドしたもの。アプリのビルドで実行ファイルの隣へ複製される（`SoundPlayerChiyomaru.Core.csproj`）

ファイルは DLL にパスで開かせず、C# で開いたストリームを読み出しの関数で渡す。opusfile はパスを UTF-8 で受け取るが、絵文字などを含むパスを開けない。libvorbisfile の `ov_fopen` は ANSI の文字コードでしか開けない。

### ビルドの設定

- Visual C++ の実行時ライブラリを取り込む（`/MT`）。依存するのは `KERNEL32.dll` だけで、VC++ の再頒布可能パッケージが入っていない PC でも動く
- 外から来たファイルを読むコードなので、制御フローガード（`/guard:cf`）、CET のシャドウスタック（`/CETCOMPAT`）、ASLR（`/DYNAMICBASE`）、DEP（`/NXCOMPAT`）を有効にする
- 最適化は `/O2`。libopus は既定の設定（浮動小数点の版。実行時に CPU を見て SSE4.1 / AVX2 の処理を選ぶ）

### 作り直し方

Visual Studio の C++ のビルドツール（Native AOT のビルドに使うものと同じ。CMake と Ninja も含まれる）と git が要る。

```powershell
./tools/Build-XiphCodecs.ps1
```

- 各ライブラリのリリースのタグを `artifacts/xiph/src` に取得し、`artifacts/xiph/build` でビルドして、`native/win-x64/xiphcodecs.dll` を置き換える
- 調査用の `xiphcodecs.pdb` は `artifacts/xiph/out` に残る（リポジトリには入れていない）
- 版を上げるときは、スクリプトのタグとこの表を直し、`tests/SoundPlayerChiyomaru.Core.Tests` の `OggTests` を通す
