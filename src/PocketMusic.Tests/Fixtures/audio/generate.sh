#!/usr/bin/env bash
# Regenerates the audio fixtures of the library tests.
#
#   generate.sh          write the fixtures next to this script and rewrite SHA256SUMS
#   generate.sh --check  generate into a temporary folder and compare with the committed SHA256SUMS
#
# Needs ffmpeg (libmp3lame, libopus, libvorbis, aac, alac, flac, wmav2) and Python 3 with mutagen 1.48
# (PYTHON=/path/to/python if mutagen is in a virtual environment). Every encoder runs in bitexact mode and
# mutagen writes without padding, so the same tools give byte-identical files; no file carries a timestamp.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
python="${PYTHON:-python3}"
check=0
if [[ "${1:-}" == "--check" ]]; then
    check=1
fi

if [[ $check -eq 1 ]]; then
    out="$(mktemp -d)"
else
    out="$here"
fi

ff() {
    # -fflags applies to the file that follows it: bitexact for the output (no random Ogg serials or Matroska UIDs).
    local output="${*: -1}"
    ffmpeg -hide_banner -loglevel error -y "${@:1:$#-1}" -fflags +bitexact "$output"
}

sine() {
    # $1 duration in seconds, $2 sample rate
    printf 'sine=frequency=440:duration=%s:sample_rate=%s' "$1" "$2"
}

work="$(mktemp -d)"
trap 'rm -rf "$work"; [[ $check -eq 1 ]] && rm -rf "$out"' EXIT

# Images: two valid covers and one that does not decode.
ff -f lavfi -i color=c=red:s=32x32 -frames:v 1 -flags +bitexact "$out/cover-red.jpg"
ff -f lavfi -i color=c=blue:s=32x32 -frames:v 1 -flags +bitexact "$out/cover-blue.png"
printf '\xff\xd8\xff\xe0this is not a jpeg' > "$out/broken.jpg"

# Untagged bases.
ff -f lavfi -i "$(sine 1 44100)" -ac 1 -c:a libmp3lame -b:a 32k -flags:a +bitexact -id3v2_version 0 -write_id3v1 0 -write_xing 0 "$out/plain.mp3"
ff -f lavfi -i "$(sine 1 44100)" -ac 1 -c:a aac -b:a 32k -flags:a +bitexact "$out/plain.m4a"
ff -f lavfi -i "$(sine 0.5 8000)" -ac 1 -c:a flac -flags:a +bitexact "$out/plain.flac"
ff -f lavfi -i "$(sine 1 48000)" -ac 1 -c:a libopus -b:a 16k -flags:a +bitexact "$out/plain.opus"
ff -f lavfi -i "$(sine 1 44100)" -ac 1 -c:a libvorbis -q:a 0 -flags:a +bitexact "$out/plain.ogg"

# Formats the library rejects.
ff -f lavfi -i "$(sine 0.5 8000)" -ac 1 -c:a alac -flags:a +bitexact "$out/alac.m4a"
ff -f lavfi -i "$(sine 0.5 8000)" -ac 1 -c:a flac -flags:a +bitexact -f ogg "$out/ogg-flac.oga"
ff -f lavfi -i "$(sine 1 8000)" -ac 1 -c:a pcm_u8 -flags:a +bitexact "$out/pcm.wav"
ff -f lavfi -i "$(sine 1 22050)" -ac 1 -c:a wmav2 -b:a 32k -flags:a +bitexact "$out/audio.wma"

# WebM with Opus: yt-dlp without ffmpeg writes no tags into it.
ff -f lavfi -i "$(sine 1 48000)" -ac 1 -c:a libopus -b:a 16k -flags:a +bitexact -f webm "$out/webm-opus.webm"
# Several short clusters give the download regression fixture a seek table.
ff -f lavfi -i "$(sine 2 48000)" -ac 1 -c:a libopus -b:a 64k -flags:a +bitexact -cluster_time_limit 400 -map_metadata -1 "$out/download-cues.webm"

# An HLS stream with fMP4 segments as yt-dlp without ffmpeg writes it (SoundCloud AAC): the init segment and the segments end to end.
ff -f lavfi -i "$(sine 6 44100)" -ac 1 -c:a aac -b:a 32k -flags:a +bitexact -f hls -hls_time 2 -hls_segment_type fmp4 -hls_playlist_type vod \
    -hls_fmp4_init_filename init.mp4 -hls_segment_filename "$work/hls%d.m4s" "$work/hls.m3u8"
cat "$work/init.mp4" "$work"/hls[0-9].m4s > "$out/hls-fmp4.m4a"

"$python" - "$out" <<'PY'
import os
import shutil
import struct
import sys

from mutagen.flac import FLAC, Picture
from mutagen.id3 import (APIC, ID3, TALB, TCMP, TCON, TDRC, TIT2, TPE1, TPE2, TPOS, TRCK, TSRC, TXXX, TYER, UFID,
                         MakeID3v1)
from mutagen.mp4 import MP4, MP4FreeForm
from mutagen.oggopus import OggOpus
from mutagen.oggvorbis import OggVorbis

out = sys.argv[1]
red = open(os.path.join(out, "cover-red.jpg"), "rb").read()
blue = open(os.path.join(out, "cover-blue.png"), "rb").read()

TITLE = "Звезда по имени Солнце"
REC_MBID = "a1b2c3d4-0000-4000-8000-000000000001"
REL_MBID = "a1b2c3d4-0000-4000-8000-000000000002"
RG_MBID = "a1b2c3d4-0000-4000-8000-000000000003"
ART_MBID = "a1b2c3d4-0000-4000-8000-000000000004"
NO_PADDING = lambda info: 0


def path(name):
    return os.path.join(out, name)


def copy(source, target):
    shutil.copyfile(path(source), path(target))
    return path(target)


def cp1251_as_latin1(text):
    # The bytes of cp1251 text stored in an ISO-8859-1 frame, as a Latin-1 reader sees them.
    return text.encode("cp1251").decode("latin-1")


# ID3v2.3, UTF-16: Cyrillic, ReplayGain, MusicBrainz, ISRC, a front cover.
f = copy("plain.mp3", "id3v23-utf16.mp3")
tags = ID3()
tags.add(TIT2(encoding=1, text=TITLE))
tags.add(TPE1(encoding=1, text="Кино"))
tags.add(TALB(encoding=1, text=TITLE))
tags.add(TPE2(encoding=1, text="Кино"))
tags.add(TRCK(encoding=1, text="6/10"))
tags.add(TPOS(encoding=1, text="1/1"))
tags.add(TYER(encoding=1, text="1989"))
tags.add(TCON(encoding=1, text="Рок"))
tags.add(TSRC(encoding=1, text="SUA018900006"))
tags.add(UFID(owner="http://musicbrainz.org", data=REC_MBID.encode("ascii")))
tags.add(TXXX(encoding=1, desc="MusicBrainz Album Id", text=REL_MBID))
tags.add(TXXX(encoding=1, desc="MusicBrainz Release Group Id", text=RG_MBID))
tags.add(TXXX(encoding=1, desc="MusicBrainz Artist Id", text=ART_MBID))
tags.add(TXXX(encoding=1, desc="REPLAYGAIN_TRACK_GAIN", text="-7.50 dB"))
tags.add(TXXX(encoding=1, desc="REPLAYGAIN_TRACK_PEAK", text="0.988000"))
tags.add(TXXX(encoding=1, desc="REPLAYGAIN_ALBUM_GAIN", text="-8.20 dB"))
tags.add(TXXX(encoding=1, desc="REPLAYGAIN_ALBUM_PEAK", text="1.000000"))
tags.add(APIC(encoding=0, mime="image/jpeg", type=3, desc="", data=red))
tags.save(f, v2_version=3, v1=0, padding=NO_PADDING)

# ID3v2.4, UTF-8: two artists, two discs, compilation flag; the first picture is not the front cover.
f = copy("plain.mp3", "id3v24-utf8.mp3")
tags = ID3()
tags.add(TIT2(encoding=3, text=TITLE))
tags.add(TPE1(encoding=3, text=["Кино", "Виктор Цой"]))
tags.add(TALB(encoding=3, text="Последний герой"))
tags.add(TDRC(encoding=3, text="1989-01-01"))
tags.add(TRCK(encoding=3, text="2"))
tags.add(TPOS(encoding=3, text="2/2"))
tags.add(TCMP(encoding=3, text="1"))
tags.add(APIC(encoding=3, mime="image/png", type=0, desc="back", data=blue))
tags.add(APIC(encoding=3, mime="image/jpeg", type=3, desc="front", data=red))
tags.save(f, v2_version=4, v1=0, padding=NO_PADDING)

# ID3v2.3 frames in ISO-8859-1 that hold cp1251 bytes.
f = copy("plain.mp3", "cp1251-id3v23.mp3")
tags = ID3()
tags.add(TIT2(encoding=0, text=cp1251_as_latin1("Группа крови")))
tags.add(TPE1(encoding=0, text=cp1251_as_latin1("Кино")))
tags.add(TALB(encoding=0, text=cp1251_as_latin1("Группа крови")))
tags.add(TYER(encoding=0, text="1988"))
tags.add(TRCK(encoding=0, text="1"))
tags.add(TCON(encoding=0, text=cp1251_as_latin1("Рок")))
tags.save(f, v2_version=3, v1=0, padding=NO_PADDING)

# Genuine Latin-1 in ISO-8859-1 frames.
f = copy("plain.mp3", "latin1-id3v23.mp3")
tags = ID3()
tags.add(TIT2(encoding=0, text="Ace of Spades"))
tags.add(TPE1(encoding=0, text="Motörhead"))
tags.add(TALB(encoding=0, text="Café del Mar"))
tags.save(f, v2_version=3, v1=0, padding=NO_PADDING)

# Only an ID3v1 tag, in cp1251.
v1 = ID3()
v1.add(TIT2(encoding=0, text=cp1251_as_latin1("Город золотой")))
v1.add(TPE1(encoding=0, text=cp1251_as_latin1("Аквариум")))
v1.add(TALB(encoding=0, text=cp1251_as_latin1("Десять стрел")))
v1.add(TDRC(encoding=0, text="1986"))
with open(path("cp1251-id3v1.mp3"), "wb") as target:
    target.write(open(path("plain.mp3"), "rb").read())
    target.write(MakeID3v1(v1))

# A tag block that cannot be parsed: the first frame claims more bytes than the tag has; the audio is intact.
body = b"TIT2" + struct.pack(">I", 0x7FFFFFF0) + b"\x00\x00" + b"\x00garbage" + b"\x00" * 46
size = len(body)
syncsafe = bytes([(size >> 21) & 0x7F, (size >> 14) & 0x7F, (size >> 7) & 0x7F, size & 0x7F])
with open(path("broken-tags.mp3"), "wb") as target:
    target.write(b"ID3\x03\x00\x00" + syncsafe + body)
    target.write(open(path("plain.mp3"), "rb").read())

# A file cut inside its tag block: nothing left to recognise.
data = open(path("id3v23-utf16.mp3"), "rb").read()
with open(path("truncated.mp3"), "wb") as target:
    target.write(data[:200])

# MP4 (AAC): Cyrillic, compilation flag, ReplayGain and MusicBrainz in freeform atoms.
f = copy("plain.m4a", "aac.m4a")
mp4 = MP4(f)
mp4["\xa9nam"] = [TITLE]
mp4["\xa9ART"] = ["Кино"]
mp4["\xa9alb"] = ["Сборник"]
mp4["trkn"] = [(3, 12)]
mp4["disk"] = [(1, 1)]
mp4["\xa9day"] = ["1989"]
mp4["cpil"] = True
mp4["----:com.apple.iTunes:replaygain_track_gain"] = [MP4FreeForm(b"-6.00 dB")]
mp4["----:com.apple.iTunes:MusicBrainz Track Id"] = [MP4FreeForm(REC_MBID.encode("ascii"))]
mp4.save(padding=NO_PADDING)

# FLAC: Vorbis comments, MusicBrainz, ReplayGain, a front cover.
f = copy("plain.flac", "flac.flac")
flac = FLAC(f)
flac["TITLE"] = TITLE
flac["ARTIST"] = "Кино"
flac["ALBUM"] = "Звезда по имени Солнце"
flac["ALBUMARTIST"] = "Кино"
flac["TRACKNUMBER"] = "1"
flac["DISCNUMBER"] = "1"
flac["DATE"] = "1989"
flac["GENRE"] = "Рок"
flac["ISRC"] = "SUA018900001"
flac["MUSICBRAINZ_TRACKID"] = REC_MBID
flac["MUSICBRAINZ_ALBUMID"] = REL_MBID
flac["MUSICBRAINZ_RELEASEGROUPID"] = RG_MBID
flac["REPLAYGAIN_TRACK_GAIN"] = "-3.10 dB"
flac["REPLAYGAIN_TRACK_PEAK"] = "0.500000"
picture = Picture()
picture.type = 3
picture.mime = "image/jpeg"
picture.width = 32
picture.height = 32
picture.depth = 24
picture.data = red
flac.add_picture(picture)
flac.save(padding=NO_PADDING)
copy("flac.flac", "flac-as.mp3")

# Ogg Opus with R128 gains (Q7.8 dB relative to -23 LUFS).
f = copy("plain.opus", "opus.opus")
opus = OggOpus(f)
opus["TITLE"] = TITLE
opus["ARTIST"] = "Кино"
opus["R128_TRACK_GAIN"] = "-2560"
opus["R128_ALBUM_GAIN"] = "-512"
opus.save(padding=NO_PADDING)

# Ogg Vorbis with the compilation flag.
f = copy("plain.ogg", "vorbis.ogg")
vorbis = OggVorbis(f)
vorbis["TITLE"] = TITLE
vorbis["ARTIST"] = "Кино"
vorbis["ALBUM"] = "Сборник"
vorbis["COMPILATION"] = "1"
vorbis.save(padding=NO_PADDING)
PY

cd "$out"
if [[ $check -eq 1 ]]; then
    sha256sum -c --quiet "$here/SHA256SUMS"
    echo "Fixtures match SHA256SUMS."
else
    find . -maxdepth 1 -type f ! -name generate.sh ! -name SHA256SUMS ! -name README.md -printf '%f\n' | LC_ALL=C sort \
        | xargs sha256sum > SHA256SUMS
    ls -l
fi
