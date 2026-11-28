"""Independent version-1 file fixture; requires Python cryptography."""
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
import struct,hashlib,sys,pathlib
h=bytearray(128);h[:8]=b'VLTAV001'
data=bytes((i*17+31)&255 for i in range(150000));size=65536;iterations=100000
struct.pack_into('<IIIIQ',h,8,1,128,size,iterations,len(data))
h[32:48]=bytes(range(16));h[48:64]=bytes(range(16,32));h[64:76]=bytes(range(12))
key=bytes(range(32));wrapping=hashlib.pbkdf2_hmac('sha256',b'fixture-password-2026',h[32:48],iterations,32)
wrapped=AESGCM(wrapping).encrypt(bytes(h[64:76]),key,bytes(h[:76]));h[76:108]=wrapped[:32];h[108:124]=wrapped[32:]
out=bytearray(h);hh=hashlib.sha256(h).digest()
for index,start in enumerate(range(0,len(data),size)):
 block=data[start:start+size];nonce=b'DATA'+struct.pack('<Q',index);aad=hh+struct.pack('<QI',index,len(block))
 out+=AESGCM(key).encrypt(nonce,block,aad)
pathlib.Path(sys.argv[1]).write_bytes(out)
