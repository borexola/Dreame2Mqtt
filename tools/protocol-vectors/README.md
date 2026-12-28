# Independent check of the miIO packet format

`vector.js` builds one miIO packet with Node's `crypto` (OpenSSL), without any code from this repository: key =
MD5(token), IV = MD5(key + token), AES-128-CBC with PKCS#7 padding, checksum = MD5(the first 16 header bytes, then the
token, then the encrypted payload).

```bash
node tools/protocol-vectors/vector.js
```

The `packet` line it prints is the `ReferencePacket` constant in `tests/Dreame2Mqtt.Tests/MiioCodecTests.cs`. If the
codec changes and that test fails, the codec is wrong, not the vector. The token in it is made up.
