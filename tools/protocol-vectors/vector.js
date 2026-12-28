// Independent reference for the miIO packet format, using Node's crypto (OpenSSL).
const crypto = require('crypto');
const token = Buffer.from('00112233445566778899aabbccddeeff', 'hex');
const key = crypto.createHash('md5').update(token).digest();
const iv = crypto.createHash('md5').update(key).update(token).digest();
const payload = Buffer.from('{"id":1,"method":"miIO.info","params":[]}', 'utf8');
const cipher = crypto.createCipheriv('aes-128-cbc', key, iv);
const enc = Buffer.concat([cipher.update(payload), cipher.final()]);
const header = Buffer.alloc(32, 0);
header.writeUInt16BE(0x2131, 0);
header.writeUInt16BE(32 + enc.length, 2);
header.writeUInt32BE(0, 4);
header.writeUInt32BE(412345678, 8);
header.writeUInt32BE(123456, 12);
const sum = crypto.createHash('md5').update(header.subarray(0, 16)).update(token).update(enc).digest();
sum.copy(header, 16);
console.log('key', key.toString('hex'));
console.log('iv', iv.toString('hex'));
console.log('packet', Buffer.concat([header, enc]).toString('hex'));
