"""Independent stdlib oracle for the public fixed test vectors, no live secrets."""

import hashlib
import hmac
import json
import struct

key = bytes(range(32))
startup = bytes(range(160, 176))
client_nonce = bytes(range(32, 64))
server_nonce = bytes(range(64, 96))
version, role = 1, 2
body = struct.pack("<II16s32s32s", version, role, startup, client_nonce, server_nonce)
hello = b"HWTIOH01" + struct.pack("<II16s32s", version, role, startup, client_nonce)
server = hmac.digest(key, b"HWT-IO-SERVER\x01\0\0" + body, "sha256")
client = hmac.digest(key, b"HWT-IO-CLIENT\x01\0\0" + body, "sha256")
challenge = b"HWTIOS01" + body + server
proof = b"HWTIOC01" + body + client
assert len(body) == 88 and len(hello) == 64 and len(challenge) == len(proof) == 128
print(json.dumps({"server": server.hex(), "client": client.hex(),
                  "transcript": hashlib.sha256(hello + challenge + proof).hexdigest()}, sort_keys=True))
