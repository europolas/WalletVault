#!/usr/bin/env python3
"""Build the multi-size transparent Windows icon from our simple vector geometry.
Only Python's standard library; source geometry matches Assets/WalletVault.svg.
"""
from pathlib import Path
import struct,zlib
root=Path(__file__).resolve().parents[1]
polygons=[([(128,12),(228,48),(228,116),(212,164),(176,208),(128,244),(80,208),(44,164),(28,116),(28,48)],(0,95,184,255)), ([(128,36),(208,64),(208,112),(194,154),(160,194),(128,220),(96,194),(62,154),(48,112),(48,64)],(255,255,255,255)), ([(128,80),(168,124),(128,168),(88,124)],(0,95,184,255))]
def inside(x,y,points):
    result=False; previous=points[-1]
    for point in points:
        a,b=previous,point
        if (a[1]>y)!=(b[1]>y) and x<(b[0]-a[0])*(y-a[1])/(b[1]-a[1])+a[0]:result=not result
        previous=point
    return result
def chunk(name,data):return struct.pack('>I',len(data))+name+data+struct.pack('>I',zlib.crc32(name+data))
def png(size):
    raw=bytearray()
    for y in range(size):
        raw.append(0)
        for x in range(size):
            samples=[]
            for sy in range(4):
                for sx in range(4):
                    col=(0,0,0,0)
                    for points,color in polygons:
                        if inside((x+(sx+.5)/4)*256/size,(y+(sy+.5)/4)*256/size,points):col=color
                    samples.append(col)
            alpha=sum(c[3] for c in samples);raw.extend([round(sum(c[k]*c[3] for c in samples)/alpha) if alpha else 0 for k in range(3)]+[round(alpha/16)])
    return b'\x89PNG\r\n\x1a\n'+chunk(b'IHDR',struct.pack('>IIBBBBB',size,size,8,6,0,0,0))+chunk(b'IDAT',zlib.compress(raw,9))+chunk(b'IEND',b'')
sizes=[16,20,24,32,40,48,64,96,128,256];images=[png(n) for n in sizes];offset=6+16*len(sizes);entries=[]
for size,data in zip(sizes,images):
    entries.append(struct.pack('<BBBBHHII',size%256,size%256,0,0,1,32,len(data),offset));offset+=len(data)
(root/'apps/windows/Assets/WalletVault.ico').write_bytes(struct.pack('<HHH',0,1,len(sizes))+b''.join(entries)+b''.join(images))
