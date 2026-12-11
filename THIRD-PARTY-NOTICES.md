The outlined and filled icon fonts in PocketMusic are static subsets of Material Symbols Rounded by Google. The subsets use weight 400 and optical size 24. The upstream font and the subsets are distributed under the [Apache License 2.0](build/icons/LICENSE).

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

## WTelegramClient

[WTelegramClient 4.4.13 on NuGet](https://www.nuget.org/packages/WTelegramClient/4.4.13) is licensed under MIT.
The full [license](src/PocketMusic/Assets/Licenses/WTelegramClient.txt) is bundled in the app.
The package SHA-256 is `f32821e37df573ea803547de20f5d2e4f80b2727138b576043a3ecf89883e819`.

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

## Audio analyzer

The native analyzer uses [ebur128 0.1.11](https://crates.io/crates/ebur128/0.1.11) (MIT),
[rusty-chromaprint 0.3.0](https://crates.io/crates/rusty-chromaprint/0.3.0) (MIT) and
[RustFFT 6.4.1](https://crates.io/crates/rustfft/6.4.1) (MIT or Apache-2.0).
The complete resolved dependency versions are in `native/pmaudio/Cargo.lock`.

## Placeholder artwork

The WebP pictures in `src/PocketMusic/Assets/Placeholders` are 512 px square. The six covers
(`cover-{blue,teal,plum,amber,rose,sage}.webp`), `artist-blue.webp` and `playlist.webp` were made for PocketMusic, for the app's own use.
The other five artist pictures (`artist-{teal,plum,amber,rose,sage}.webp`) are recolored and rotated copies of
`artist-blue.webp`. The pictures contain no third-party material and carry no third-party license.
