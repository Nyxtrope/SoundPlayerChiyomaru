"""テスト用の Ogg Vorbis・Ogg Opus のファイルを作る（OggTests が使う）。

Media Foundation には Ogg のエンコーダーがないので、テストの中では作れない。libsndfile（Python の soundfile）で作り、
タグのパケットだけを差し替えて、ページを組み直す（CRC も付け直す）。
    python -I make_ogg_fixtures.py <出力先のフォルダ>
必要なもの: pip install soundfile numpy
"""
import base64
import struct
import sys
import zlib
from pathlib import Path

import numpy as np
import soundfile as sf

out = Path(sys.argv[1])
out.mkdir(parents=True, exist_ok=True)


def png(width, height, rgba):
    """1 色の PNG（タグの画像の確かめ用。アプリで実際に表示できる正しい画像にする）。"""
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    rows = b"".join(b"\x00" + bytes(rgba) * width for _ in range(height))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b""))


PNG = png(16, 16, (0x2e, 0x8b, 0x57, 0xff))


def tone(rate, seconds, freqs, amplitude=0.25):
    t = np.arange(int(rate * seconds)) / rate
    return np.stack([amplitude * np.sin(2 * np.pi * f * t) for f in freqs], axis=1).astype(np.float32)


def write(path, data, rate, subtype):
    # 一度に大きく渡すと、libvorbis が中でスタックに大きな領域を取って落ちる。少しずつ書く。
    with sf.SoundFile(path, "w", rate, data.shape[1], format="OGG", subtype=subtype) as f:
        for start in range(0, len(data), 4096):
            f.write(data[start:start + 4096])


# ---- Ogg のページの読み書き ----

def crc32(data):
    crc = 0
    for byte in data:
        crc ^= byte << 24
        for _ in range(8):
            crc = ((crc << 1) ^ 0x04C11DB7) & 0xFFFFFFFF if crc & 0x80000000 else (crc << 1) & 0xFFFFFFFF
    return crc


def read_pages(data):
    pages, pos = [], 0
    while pos < len(data):
        assert data[pos:pos + 4] == b"OggS"
        flags, granule, serial = data[pos + 5], struct.unpack_from("<q", data, pos + 6)[0], struct.unpack_from("<I", data, pos + 14)[0]
        count = data[pos + 26]
        lacing = list(data[pos + 27:pos + 27 + count])
        body = data[pos + 27 + count:pos + 27 + count + sum(lacing)]
        pages.append({"flags": flags, "granule": granule, "serial": serial, "lacing": lacing, "body": body})
        pos += 27 + count + sum(lacing)
    return pages


def packets_of(pages):
    packets, current = [], b""
    for page in pages:
        offset = 0
        for size in page["lacing"]:
            current += page["body"][offset:offset + size]
            offset += size
            if size < 255:
                packets.append(current)
                current = b""
    return packets


def page_bytes(flags, granule, serial, sequence, lacing, body):
    header = b"OggS" + bytes([0, flags]) + struct.pack("<qIII", granule, serial, sequence, 0) + bytes([len(lacing)]) + bytes(lacing)
    page = bytearray(header + body)
    struct.pack_into("<I", page, 22, crc32(page))
    return bytes(page)


def paginate(packets, serial, first_sequence, bos):
    """ヘッダーのパケットを、グラニュール位置 0 のページに並べる。最後のパケットでページを閉じる。"""
    lacing, body, pages = [], b"", []
    for packet in packets:
        sizes = [255] * (len(packet) // 255) + [len(packet) % 255]
        position = 0
        for size in sizes:
            if len(lacing) == 255:
                pages.append((lacing, body))
                lacing, body = [], b""
            lacing.append(size)
            body += packet[position:position + size]
            position += size
    pages.append((lacing, body))
    return [page_bytes(0x02 if bos and i == 0 else (0x01 if i > 0 and pages[i - 1][0][-1] == 255 else 0), 0, serial,
                       first_sequence + i, lacing, body) for i, (lacing, body) in enumerate(pages)]


def comment_packet(magic, comments, framing):
    vendor = b"chiyomaru-test"
    body = magic + struct.pack("<I", len(vendor)) + vendor + struct.pack("<I", len(comments))
    for comment in comments:
        encoded = comment.encode("utf-8")
        body += struct.pack("<I", len(encoded)) + encoded
    return body + (b"\x01" if framing else b"")


def retag(path, comments):
    """タグのパケットを差し替える。音声のページは中身をそのままに、通し番号と CRC だけを付け直す。"""
    pages = read_pages(path.read_bytes())
    packets = packets_of(pages)
    opus = packets[0].startswith(b"OpusHead")
    header_count = 2 if opus else 3
    # 音声は新しいページから始まる決まりなので、ヘッダーのパケットが終わるページまでを差し替える。
    seen, header_pages = 0, 0
    for page in pages:
        header_pages += 1
        seen += sum(1 for size in page["lacing"] if size < 255)
        if seen >= header_count:
            break
    serial = pages[0]["serial"]
    new_comment = comment_packet(b"OpusTags" if opus else b"\x03vorbis", comments, framing=not opus)
    head = paginate([packets[0]], serial, 0, bos=True)
    rest = paginate([new_comment] + packets[2:header_count], serial, len(head), bos=False)
    audio = [page_bytes(p["flags"], p["granule"], serial, len(head) + len(rest) + i, p["lacing"], p["body"])
             for i, p in enumerate(pages[header_pages:])]
    path.write_bytes(b"".join(head + rest + audio))


picture = struct.pack(">I", 3) + struct.pack(">I", 9) + b"image/png" + struct.pack(">I", 0) + struct.pack(">IIII", 16, 16, 32, 0) \
    + struct.pack(">I", len(PNG)) + PNG
common = ["TITLE=テストの曲", "ARTIST=一人目", "ARTIST=二人目", "ALBUM=アルバム", "ALBUMARTIST=アルバムの歌手", "TRACKNUMBER=3/12",
          "METADATA_BLOCK_PICTURE=" + base64.b64encode(picture).decode()]

# 2 秒の正弦波（440Hz、振幅 0.25、ステレオ）。Vorbis は 44.1kHz、Opus は 48kHz。
write(out / "tone.ogg", tone(44100, 2, [440, 440]), 44100, "VORBIS")
retag(out / "tone.ogg", common + ["REPLAYGAIN_TRACK_GAIN=-6.50 dB", "REPLAYGAIN_TRACK_PEAK=0.5"])
write(out / "tone.opus", tone(48000, 2, [440, 440]), 48000, "OPUS")
# R128 は Q7.8。-2560 は -10dB で、ReplayGain の基準では -5dB。REPLAYGAIN_* は Opus では使わない決まりなので、読まれないはず。
retag(out / "tone.opus", common + ["R128_TRACK_GAIN=-2560", "R128_ALBUM_GAIN=256", "REPLAYGAIN_TRACK_GAIN=+3.00 dB"])

# タグのパケットが複数のページにまたがるファイル（1 ページは最大で約 64KB）。画像は 70KB の決まった並び（画像としては読めないが、そのまま取り出せればよい）。
big = bytes(range(256)) * 280
big_picture = struct.pack(">I", 3) + struct.pack(">I", 9) + b"image/png" + struct.pack(">I", 0) + struct.pack(">IIII", 1, 1, 32, 0) \
    + struct.pack(">I", len(big)) + big
write(out / "bigtag.opus", tone(48000, 0.5, [440, 440]), 48000, "OPUS")
retag(out / "bigtag.opus", ["TITLE=前", "METADATA_BLOCK_PICTURE=" + base64.b64encode(big_picture).decode(), "ARTIST=後"])

# 6ch（1 秒）。Vorbis の並び（左前・中央・右前・左後・右後・LFE）で、チャンネルごとに違う周波数にする。LFE は低い周波数。
six = [400, 600, 800, 1000, 1200, 80]
write(out / "channels.ogg", tone(48000, 1, six), 48000, "VORBIS")
write(out / "channels.opus", tone(48000, 1, six), 48000, "OPUS")

# 連結されたファイル: 同じ形式の 2 曲（1 秒と 0.5 秒）と、2 曲目だけモノラルのもの。
write(out / "a.ogg", tone(44100, 1, [440, 440]), 44100, "VORBIS")
write(out / "b.ogg", tone(44100, 0.5, [660, 660]), 44100, "VORBIS")
write(out / "mono.ogg", tone(44100, 0.5, [660]), 44100, "VORBIS")
(out / "chained.ogg").write_bytes((out / "a.ogg").read_bytes() + (out / "b.ogg").read_bytes())
(out / "chained-mono.ogg").write_bytes((out / "a.ogg").read_bytes() + (out / "mono.ogg").read_bytes())
for name in ("a.ogg", "b.ogg", "mono.ogg"):
    (out / name).unlink()

for f in sorted(out.glob("*.o*")):
    print(f.name, f.stat().st_size)
