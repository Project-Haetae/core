# Builds the native-*.dll test fixtures: minimal PE files that hold only an import table (and a delay-load table).
# They contain no code at all, so nothing in them can run; Haetae only reads which Windows functions they name.
# Usage: python -I make.py <out dir>
import struct, sys, os

out = sys.argv[1]

def pe(imports, delay=(), is64=False):
    """imports/delay: [(module, [function, ...])]. One section (.idata) at RVA 0x1000, file offset 0x200."""
    sect_rva, sect_off = 0x1000, 0x200
    data = bytearray()
    def put(b):
        at = len(data); data.extend(b); return sect_rva + at
    def name(s):
        return put(s.encode() + b'\0')
    def hint(s):
        r = put(b'\0\0' + s.encode() + b'\0')
        if len(data) % 2: data.append(0)
        return r
    tw = 8 if is64 else 4
    def thunks(funcs):
        rvas = [hint(f) for f in funcs]
        at = put(b'')
        for r in rvas: data.extend(struct.pack('<Q' if is64 else '<I', r))
        data.extend(b'\0' * tw)
        return at
    # descriptors are written last, at known spots: build the pieces first
    imp = [(name(m), thunks(fs)) for m, fs in imports]
    dly = [(name(m), thunks(fs)) for m, fs in delay]
    while len(data) % 4: data.append(0)
    imp_dir = put(b'')
    for n, t in imp: data.extend(struct.pack('<IIIII', t, 0, 0, n, t))
    data.extend(b'\0' * 20)
    dly_dir = put(b'') if dly else 0
    for n, t in dly: data.extend(struct.pack('<IIIIIIII', 1, n, 0, t, t, 0, 0, 0))
    if dly: data.extend(b'\0' * 32)
    while len(data) % 0x200: data.append(0)

    dos = bytearray(0x80); dos[0:2] = b'MZ'; struct.pack_into('<I', dos, 0x3C, 0x80)
    ndirs = 16
    opt_size = (112 if is64 else 96) + ndirs * 8
    coff = struct.pack('<4sHHIIIHH', b'PE\0\0', 0x8664 if is64 else 0x14C, 1, 0, 0, 0, opt_size, 0x2102)
    opt = bytearray(opt_size)
    struct.pack_into('<H', opt, 0, 0x20B if is64 else 0x10B)
    struct.pack_into('<I', opt, 32, 0x1000); struct.pack_into('<I', opt, 36, 0x200)   # section / file alignment
    struct.pack_into('<I', opt, 56, sect_rva + len(data)); struct.pack_into('<I', opt, 60, 0x200)   # image / headers size
    base = 112 if is64 else 96
    struct.pack_into('<I', opt, base - 4, ndirs)
    struct.pack_into('<II', opt, base + 1 * 8, imp_dir, 20 * (len(imp) + 1))
    if dly: struct.pack_into('<II', opt, base + 13 * 8, dly_dir, 32 * (len(dly) + 1))
    sec = struct.pack('<8sIIIIIIHHI', b'.idata', len(data), sect_rva, len(data), sect_off, 0, 0, 0, 0, 0x40000040)
    head = bytes(dos) + coff + bytes(opt) + sec
    head += b'\0' * (sect_off - len(head))
    return head + bytes(data)

files = {
    # names functions that launch programs, talk to the internet and decrypt saved logins; one download only via delay-load
    'native-bad.dll': pe([('KERNEL32.dll', ['GetTickCount', 'CreateProcessW']), ('WININET.dll', ['InternetOpenW']), ('CRYPT32.dll', ['CryptUnprotectData'])],
                         delay=[('urlmon.dll', ['URLDownloadToFileW'])]),
    'native-bad64.dll': pe([('KERNEL32.dll', ['WriteProcessMemory', 'CreateRemoteThread'])], is64=True),
    # only LoadLibrary and GetProcAddress: the shape of a packed DLL
    'native-packed.dll': pe([('KERNEL32.dll', ['LoadLibraryA', 'GetProcAddress', 'ExitProcess'])]),
    # what an ordinary native library imports: nothing flagged beyond the native DLL itself
    'native-plain.dll': pe([('KERNEL32.dll', ['GetTickCount', 'VirtualAlloc', 'VirtualFree', 'LoadLibraryW', 'GetProcAddress', 'GetModuleHandleW', 'GetLastError', 'Sleep', 'CloseHandle', 'CreateFileW']), ('USER32.dll', ['GetKeyState'])]),
}
os.makedirs(out, exist_ok=True)
for n, b in files.items():
    with open(os.path.join(out, n), 'wb') as f: f.write(b)
