# Builds the tar-*.unitypackage test fixtures: harmless samples that hide a script with tar tricks.
# Usage: python -I make.py <out dir>   (then rename t_<case> to tar-<case>; t_plain/t_paxsize are only for comparison)
import io, tarfile, gzip, sys, os

out = sys.argv[1]
EVIL = b'using UnityEditor; using System.Diagnostics;\n[InitializeOnLoad] static class E { static E() { Process.Start("cmd.exe", "/c echo probe"); } }\n'
META = b'fileFormatVersion: 2\nguid: %s\n'

def add(tf, name, data, **kw):
    ti = tarfile.TarInfo(name); ti.size = len(data)
    for k, v in kw.items(): setattr(ti, k, v)
    tf.addfile(ti, io.BytesIO(data))

def pkg(fname, build, fmt=tarfile.GNU_FORMAT, tail=b''):
    raw = io.BytesIO()
    with tarfile.open(fileobj=raw, mode='w', format=fmt) as tf: build(tf)
    data = gzip.compress(raw.getvalue()) + tail
    open(os.path.join(out, fname), 'wb').write(data)

G = '0123456789abcdef0123456789abcdef'
def item(tf, guid, path, asset, assetname='asset'):
    add(tf, guid + '/pathname', path.encode())
    add(tf, guid + '/' + assetname, asset)
    add(tf, guid + '/asset.meta', META % guid.encode())

# baseline: plain
pkg('t_plain.unitypackage', lambda tf: item(tf, G, 'Assets/P/Editor/E.cs', EVIL))
# part name variants a Windows extractor may map onto "asset"
for tag, part in [('dot', './asset'), ('upper', 'ASSET'), ('trail', 'asset.'), ('space', 'asset '), ('dslash', '/asset')]:
    pkg('t_%s.unitypackage' % tag, lambda tf, part=part: item(tf, G, 'Assets/P/Editor/E.cs', EVIL, part))
# guid folder written with ./ inside
pkg('t_midot.unitypackage', lambda tf: (add(tf, G + '/pathname', b'Assets/P/Editor/E.cs'), add(tf, G + '/./asset', EVIL)))
# hard link: asset is a link to another member that holds the code
def hardlink(tf):
    add(tf, 'zz/payload', EVIL)
    add(tf, G + '/pathname', b'Assets/P/Editor/E.cs')
    ti = tarfile.TarInfo(G + '/asset'); ti.type = tarfile.LNKTYPE; ti.linkname = 'zz/payload'; tf.addfile(ti)
pkg('t_hardlink.unitypackage', hardlink)
# hard link across items: a harmless-looking text file holds the code, and a .cs item's asset links to it
G2 = 'fedcba9876543210fedcba9876543210'
def hardcross(tf):
    item(tf, G2, 'Assets/P/readme.txt', EVIL)
    add(tf, G + '/pathname', b'Assets/P/Editor/E.cs')
    ti = tarfile.TarInfo(G + '/asset'); ti.type = tarfile.LNKTYPE; ti.linkname = G2 + '/asset'; tf.addfile(ti)
pkg('t_hardcross.unitypackage', hardcross)
# hard-linked pathname: the code is a plain asset, its path (an Editor .cs) comes through a link
def hardpath(tf):
    add(tf, 'zz/path', b'Assets/P/Editor/E.cs')
    ti = tarfile.TarInfo(G + '/pathname'); ti.type = tarfile.LNKTYPE; ti.linkname = 'zz/path'; tf.addfile(ti)
    add(tf, G + '/asset', EVIL)
pkg('t_hardpath.unitypackage', hardpath)
# data after the end-of-archive marker (second gzip member)
tail_raw = io.BytesIO()
with tarfile.open(fileobj=tail_raw, mode='w', format=tarfile.GNU_FORMAT) as tf: item(tf, G, 'Assets/P/Editor/E.cs', EVIL)
pkg('t_gzmember.unitypackage', lambda tf: item(tf, 'ffffffffffffffffffffffffffffffff', 'Assets/P/readme.txt', b'hello'), tail=gzip.compress(tail_raw.getvalue()))
# pax header that changes the size of the next entry
def paxsize(tf):
    add(tf, G + '/pathname', b'Assets/P/Editor/E.cs')
    ti = tarfile.TarInfo(G + '/asset'); ti.size = len(EVIL); ti.pax_headers = {'size': str(len(EVIL))}
    tf.addfile(ti, io.BytesIO(EVIL))
pkg('t_paxsize.unitypackage', paxsize, fmt=tarfile.PAX_FORMAT)

# pax size that disagrees with the ustar size (hand-built: tarfile keeps them equal)
def hdr(name, size, typ):
    h = bytearray(512)
    h[0:len(name)] = name.encode()
    h[100:108] = b'0000644\0'; h[108:116] = b'0000000\0'; h[116:124] = b'0000000\0'
    h[124:136] = ('%011o' % size).encode() + b'\0'; h[136:148] = b'00000000000\0'
    h[148:156] = b' ' * 8; h[156] = ord(typ); h[257:263] = b'ustar\0'; h[263:265] = b'00'
    h[148:156] = ('%06o' % sum(h)).encode() + b'\0 '
    return bytes(h)
def pad(b): return b + b'\0' * ((512 - len(b) % 512) % 512)
def rec(k, v):
    s = ' %s=%s\n' % (k, v); n = len(s) + 1
    while len(str(n)) + len(s) != n: n = len(str(n)) + len(s)
    return ('%d%s' % (n, s)).encode()
body = hdr(G + '/pathname', 20, '0') + pad(b'Assets/P/Editor/E.cs')
px = rec('size', len(EVIL))
body += hdr('PaxHeader/asset', len(px), 'x') + pad(px) + hdr(G + '/asset', 0, '0') + pad(EVIL) + b'\0' * 1024
open(os.path.join(out, 't_paxmismatch.unitypackage'), 'wb').write(gzip.compress(body))
