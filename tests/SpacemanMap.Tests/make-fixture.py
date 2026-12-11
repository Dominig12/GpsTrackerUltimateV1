import pathlib, struct, zlib, sys
root=pathlib.Path(sys.argv[1])
root.mkdir(parents=True,exist_ok=True)
def chunk(t,d):
    return struct.pack('>I',len(d))+t+d+struct.pack('>I',zlib.crc32(t+d)&0xffffffff)
desc='# BEGIN DMI\nversion = 4.0\n\twidth = 32\n\theight = 32\nstate = "red"\n\tdirs = 1\n\tframes = 1\nstate = "blue"\n\tdirs = 1\n\tframes = 1\n# END DMI\n'
pixels=b''.join(b'\x00'+bytes([255,0,0,255])*32+bytes([0,0,255,255])*32 for _ in range(32))
(root/'tiles.dmi').write_bytes(b'\x89PNG\r\n\x1a\n'+chunk(b'IHDR',struct.pack('>IIBBBBB',64,32,8,6,0,0,0))+chunk(b'zTXt',b'Description\x00\x00'+zlib.compress(desc.encode()))+chunk(b'IDAT',zlib.compress(pixels))+chunk(b'IEND',b''))
(root/'fixture.dme').write_text('#include "fixture.dm"\n')
(root/'fixture.dm').write_text("/turf/test\n\ticon = 'tiles.dmi'\n\ticon_state = \"red\"\n/turf/test/blue\n\ticon_state = \"blue\"\n/area/test\n")
(root/'fixture.dmm').write_text('"a" = (/turf/test,/area/test)\n"b" = (/turf/test/blue,/area/test)\n(1,1,1) = {"\n'+('a'*17+'\n')+('b'*17+'\n')+'"}\n(1,1,2) = {"\n'+('b'*17+'\n')+('a'*17+'\n')+'"}\n')
