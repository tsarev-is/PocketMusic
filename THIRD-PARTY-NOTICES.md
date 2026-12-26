The outlined and filled icon fonts in PocketMusic are static subsets of Material Symbols Rounded by Google. The subsets use weight 400 and optical size 24. The upstream font and the subsets are distributed under the [Apache License 2.0](build/icons/LICENSE).

## libmpv

The desktop client plays music with [libmpv](https://mpv.io/) (GPL 2.0 or later, or LGPL 2.1 or later, depending on the build), which is loaded while the client runs. The source of the client does not contain it, its packages do:

- the AppImage holds libmpv, FFmpeg and the libraries they need, unchanged from Debian 12 apart from the path they look for each other in; an empty library made by `build/desktop/collect-libmpv.sh` stands in for libarchive, which the client does not use. Their licenses and the exact source packages are listed inside, in `usr/share/licenses/libraries`; the sources are at [snapshot.debian.org](https://snapshot.debian.org/);
- the installer for Windows holds `libmpv-2.dll` from the builds of [shinchiro](https://github.com/shinchiro/mpv-winbuild-cmake), which include FFmpeg and are distributed under the GPL 3.0. The sources and the way they are built are in that repository; `build/desktop/fetch.sh` names the exact build and its commit of [mpv](https://github.com/mpv-player/mpv).

You may replace these libraries with your own builds of them. The AppImage starts with the [runtime of AppImage](https://github.com/AppImage/type2-runtime) (MIT), the installer is made with [NSIS](https://nsis.sourceforge.io/) (zlib license).

## Droid Sans Fallback

The desktop client brings the font [Droid Sans Fallback](https://android.googlesource.com/platform/frameworks/base/) by Google for Chinese, Japanese and Korean text on a system without a font of its own for it. `src/PocketMusic.Desktop/Assets/Fonts/DroidSansFallback.ttf` is unchanged, as Debian ships it in `fonts-droid-fallback`. It is distributed under the [Apache License 2.0](build/icons/LICENSE).

## Source signs

The one-color signs of YouTube, YouTube Music, SoundCloud and Bandcamp in `src/PocketMusic/DesignSystem/Controls/SourceIcon.cs` are taken from [Simple Icons](https://simpleicons.org/) (CC0 1.0). The signs are trademarks of their owners; they only name the source of a result.

## Snowball stemmers

The Russian and English (Porter) word-form stemmers in `src/PocketMusic.Core/Search/Stemming` are ports of the Snowball algorithms `russian.sbl` and `porter.sbl` from the [Snowball project](https://snowballstem.org/). Snowball is distributed under the BSD 3-Clause licence:

```
Copyright (c) 2001, Dr Martin Porter
Copyright (c) 2004,2005, Richard Boulton
Copyright (c) 2013, Yoshiki Shibukawa
Copyright (c) 2006-2025, Olly Betts
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions
are met:

  1. Redistributions of source code must retain the above copyright notice,
     this list of conditions and the following disclaimer.
  2. Redistributions in binary form must reproduce the above copyright notice,
     this list of conditions and the following disclaimer in the documentation
     and/or other materials provided with the distribution.
  3. Neither the name of the Snowball project nor the names of its contributors
     may be used to endorse or promote products derived from this software
     without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

The test samples `src/PocketMusic.Tests/Resources/Search/Stemming/*.tsv` are 1 000-word excerpts of the official Snowball vocabularies (`snowball-data`, BSD 3-Clause as above).

## Soulseek.NET

[Soulseek 10.0.2 on NuGet](https://www.nuget.org/packages/Soulseek/10.0.2) is licensed under GPL-3.0-only with additional terms.
The full [license](src/PocketMusic/Assets/Licenses/Soulseek.txt) is bundled in the app.
The package SHA-256 is `2571fa6f7cccd69678eedd9613deb877e06d1e41eb3961c467ea9f49d972d4c9`.
PocketMusic uses protocol minor version `838172611`.

## Extractor runtime artifacts

[The build lock](build/extractor.lock) records source URLs and SHA-256 pins for the two downloaded artifacts.

| Artifact | Version and license | SHA-256 |
| --- | --- | --- |
| [youtubedl-android `library` AAR](https://central.sonatype.com/artifact/io.github.junkfood02.youtubedl-android/library/0.18.1) | 0.18.1, GPL-3.0. Supplies the Python 3.12 launcher and prefix, plus QuickJS 2025-04-26. | `579b5fb480892b1abc2b218c2089699d52759cc8d7ba256bf876453f0365faef` |
| [yt-dlp zipapp](https://github.com/yt-dlp/yt-dlp/releases/tag/2026.11.23) | 2026.11.23, Unlicense, with MIT and ISC components. [Upstream licensing details](https://github.com/yt-dlp/yt-dlp/blob/master/THIRD_PARTY_LICENSES.txt). | `e8665ed64d6b9172773e812f891fb707a0cb1ee8d9ef4fc1acb00cabee4c5256` |

The APK uses three prebuilt files per ABI from the AAR's `jni/<abi>/` entries. The Python payload includes
[Python under the PSF License](https://docs.python.org/3.12/license.html) and third-party libraries such as
[OpenSSL under Apache-2.0](https://openssl-library.org/source/license/), [PyCryptodome under BSD-2-Clause and public-domain terms](https://www.pycryptodome.org/src/license), and
[Mutagen under GPL-2.0-or-later](https://github.com/quodlibet/mutagen/blob/main/COPYING).
[QuickJS is MIT-licensed](https://github.com/bellard/quickjs/blob/master/LICENSE).

The lock file lists the components of both archives. Their license texts are bundled in [Assets/Licenses](src/PocketMusic/Assets/Licenses)
and shown in the app under «Лицензии». Entries with the AAR version refer to the pinned Android package.

| ABI | File | SHA-256 |
| --- | --- | --- |
| arm64-v8a | `libpython.so` | `58ba29cfc5a6d88281c07b2b480fb1d8cce1b78f280b002347f792cfd9cf5901` |
| arm64-v8a | `libpython.zip.so` | `7edecb6c9bd3a94456168d44911d8aea9f917bedef90c320a29500d92ac3eb62` |
| arm64-v8a | `libqjs.so` | `a0fe160a8cd76eec34132f945664856e96687d701e3b1ff28dff44ea1fad13bc` |
| x86_64 (emulator) | `libpython.so` | `894dd7e4f8dcc47dd8e87b5d2696e0e6eb03d125683e8b81475682fb8f619e87` |
| x86_64 (emulator) | `libpython.zip.so` | `27caa316e09681ada860fdb6b35c1914e541e266e674141361758ac127fe2f15` |
| x86_64 (emulator) | `libqjs.so` | `d295c3d13f5cbd17ac8de1a4e4352ac7099617e3cfa2706977a7c2ac7092b487` |

Release APKs build for arm64-v8a by default. Debug and explicit single-RID Release verification can target x86_64.
[Bouncy Castle Cryptography](https://www.bouncycastle.org/licence.html) 2.7.0 verifies OpenPGP signatures using the
[yt-dlp signing key](https://github.com/yt-dlp/yt-dlp/blob/master/public.key) pinned to fingerprint
`AC0CBBE6848D6A873464AF4E57CF65933B5A7581`.

## JavaScript engine of the WebView

[AndroidX JavaScriptEngine 1.1.1](https://developer.android.com/jetpack/androidx/releases/javascriptengine#1.1.1) (Apache-2.0) lets the app
run the JavaScript challenges of YouTube in the sandbox of the system WebView. [The build](build/javascriptengine.targets) downloads the
[AAR from Google's Maven repository](https://dl.google.com/android/maven2/androidx/javascriptengine/javascriptengine/1.1.1/javascriptengine-1.1.1.aar)
and checks its SHA-256 `cd941752c295975f1d405e07b3ca935d4c3b1b7e63c8f1cea1e64375facf31a9`. Its dependencies (AndroidX Annotation,
Concurrent Futures and Core, Guava, JSpecify) are packages the app ships already.

## QR codes

[ZXing.Net 0.16.11](https://www.nuget.org/packages/ZXing.Net/0.16.11) (Apache-2.0) draws the QR code of the sync on the computer and reads it on the
phone. It has no dependencies of its own and works without a network.

## Audio analyzer

The native analyzer uses [ebur128 0.1.11](https://crates.io/crates/ebur128/0.1.11) (MIT),
[rusty-chromaprint 0.3.0](https://crates.io/crates/rusty-chromaprint/0.3.0) (MIT) and
[RustFFT 6.4.1](https://crates.io/crates/rustfft/6.4.1) (MIT or Apache-2.0).
The complete resolved dependency versions are in `native/pmaudio/Cargo.lock`.

## Sound models

[ONNX Runtime 1.32.0](https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime/1.32.0) (MIT) runs the models on the phone. Its official builds
send usage events to Microsoft by default. PocketMusic removes the provider that starts them from the manifest and switches the rest off before
the library loads.

The models are not in the repository or in the APK. The app downloads them by a press of «Скачать модель» and compares each with its pinned
SHA-256.

| File and source | Bytes | SHA-256 | License |
| --- | --- | --- | --- |
| [discogs-effnet-bsdynamic-1.onnx](https://essentia.upf.edu/models/feature-extractors/discogs-effnet/discogs-effnet-bsdynamic-1.onnx) | 18,027,718 | `a280825b334797cf677939db8cd5762c0392aedd0ca6415dbc1cd083f045e43c` | CC BY-NC-SA 4.0 |
| [mood_aggressive-discogs-effnet-1.onnx](https://essentia.upf.edu/models/classification-heads/mood_aggressive/mood_aggressive-discogs-effnet-1.onnx) | 514,107 | `de36550b5d1660791ad732ed6de6ebfdc3e65dcf50b928b2578ddf103dbfb400` | CC BY-NC-SA 4.0 |
| [mood_happy-discogs-effnet-1.onnx](https://essentia.upf.edu/models/classification-heads/mood_happy/mood_happy-discogs-effnet-1.onnx) | 514,097 | `0ca322819ef137b4b87e9866bffe7370a630e6f1165184ec106326cef6f81e06` | CC BY-NC-SA 4.0 |
| [mood_party-discogs-effnet-1.onnx](https://essentia.upf.edu/models/classification-heads/mood_party/mood_party-discogs-effnet-1.onnx) | 514,097 | `c50ac2106ec2f209dd04ad48756582df0e3f3512235310d1a4a3fcc453745f04` | CC BY-NC-SA 4.0 |
| [mood_relaxed-discogs-effnet-1.onnx](https://essentia.upf.edu/models/classification-heads/mood_relaxed/mood_relaxed-discogs-effnet-1.onnx) | 514,101 | `8ba6515a1e5943a72b3b475e3a25fc7a2ff04142c3eaa6aa0716fca371efdfff` | CC BY-NC-SA 4.0 |
| [mood_sad-discogs-effnet-1.onnx](https://essentia.upf.edu/models/classification-heads/mood_sad/mood_sad-discogs-effnet-1.onnx) | 514,093 | `1a50d11c23181bdfdeabc7d6032a2dad829dfc19c3776d2ee57ef1724cb08805` | CC BY-NC-SA 4.0 |
| [danceability-discogs-effnet-1.onnx](https://essentia.upf.edu/models/classification-heads/danceability/danceability-discogs-effnet-1.onnx) | 514,101 | `9ce9b8c44f1dd5df5ffc124e5d41d67acf254232c1b90c7e057e079ab7cead73` | CC BY-NC-SA 4.0 |
| [voice_instrumental-discogs-effnet-1.onnx](https://essentia.upf.edu/models/classification-heads/voice_instrumental/voice_instrumental-discogs-effnet-1.onnx) | 514,114 | `20155e4c439714b0c45c08644b73c8e12d9dccb173bd4ab9934bf1e5aee837ca` | CC BY-NC-SA 4.0 |
| [msd-musicnn-1.onnx](https://essentia.upf.edu/models/feature-extractors/musicnn/msd-musicnn-1.onnx) | 3,168,334 | `49668ffec47e52e94b96f45930bb46a28a1368d4bdfb5c05378fa834aca616e1` | CC BY-NC-SA 4.0 |
| [deam-msd-musicnn-2.onnx](https://essentia.upf.edu/models/classification-heads/deam/deam-msd-musicnn-2.onnx) | 82,032 | `2cb8f33f188d73fcb651f7c065b049959166c7852f454a59c13e66fe2c092bde` | CC BY-NC-SA 4.0 |
| [beat_this_small0.onnx](https://huggingface.co/jenila-ai/beat-this-small0-onnx/resolve/a1e1e4a99a55e167f4a7dc2df254ae404c2729ec/beat_this_small0.onnx) | 10,401,066 | `1dbbac9e2410debf083d4002f2c2b12b61a42b3cde9b0f6fb27cc9e1b61e7517` | MIT |

- The Essentia models (version 1 of Discogs-EffNet and its heads, version 1 of MusiCNN, version 2 of the arousal and valence head) are by the
  Music Technology Group, Universitat Pompeu Fabra. The [page of the models](https://essentia.upf.edu/models.html) names CC BY-NC-SA 4.0. The
  licence file beside them is titled «Attribution-NonCommercial-NoDerivatives», but links to BY-NC-SA and allows adaptation. **This is not
  settled**, so a build does not offer the download unless `SoundModelDownload` is `true`. Essentia itself (AGPL-3.0) is not used: the
  spectrogram in `native/pmaudio/src/mel.rs` is written from the published parameters and checked against numbers Essentia printed on a PC.
- `beat_this_small0.onnx` is an export of the checkpoint `small0` of [Beat This!](https://github.com/CPJKU/beat_this) (MIT, Institute of
  Computational Perception, JKU Linz) by the Hugging Face account `jenila-ai`, revision `a1e1e4a`.
- `src/PocketMusic.Core/Analysis/Sound/discogs-styles.txt` lists the 400 styles of Discogs in the order of the outputs of Discogs-EffNet.

## Placeholder artwork

The WebP pictures in `src/PocketMusic/Assets/Placeholders` are 512 px square. The six covers
(`cover-{blue,teal,plum,amber,rose,sage}.webp`), `artist-blue.webp` and `playlist.webp` were made for PocketMusic, for the app's own use.
The other five artist pictures (`artist-{teal,plum,amber,rose,sage}.webp`) are recolored and rotated copies of
`artist-blue.webp`. The pictures contain no third-party material and carry no third-party license.
