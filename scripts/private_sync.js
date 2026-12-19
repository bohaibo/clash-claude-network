// Fixed v1 format: magic | salt | nonce | authentication tag | ciphertext.
'use strict';
const crypto = require('node:crypto');
const fs = require('node:fs');
const magic = Buffer.from('CCN-WIN-1');
const aad = Buffer.from('windows-private-config.enc/v1');

function run() {
  const [action, password, data] = JSON.parse(fs.readFileSync(0, 'utf8'));
  const seal = action === 'seal';
  const bytes = seal ? null : Buffer.from(data, 'base64');
  if (!seal && (action !== 'open' || bytes.toString('base64') !== data ||
      bytes.length <= magic.length + 44 || !bytes.subarray(0, magic.length).equals(magic))) {
    throw new Error();
  }
  const offset = magic.length;
  const salt = seal ? crypto.randomBytes(16) : bytes.subarray(offset, offset + 16);
  const nonce = seal ? crypto.randomBytes(12) : bytes.subarray(offset + 16, offset + 28);
  const key = crypto.scryptSync(password, salt, 32, {N: 131072, r: 8, p: 1, maxmem: 192 * 1024 * 1024});
  try {
    if (seal) {
      const cipher = crypto.createCipheriv('aes-256-gcm', key, nonce);
      cipher.setAAD(aad);
      const body = Buffer.concat([cipher.update(JSON.stringify(data), 'utf8'), cipher.final()]);
      return Buffer.concat([magic, salt, nonce, cipher.getAuthTag(), body]).toString('base64');
    }
    const decipher = crypto.createDecipheriv('aes-256-gcm', key, nonce, {authTagLength: 16});
    decipher.setAAD(aad);
    decipher.setAuthTag(bytes.subarray(offset + 28, offset + 44));
    return Buffer.concat([decipher.update(bytes.subarray(offset + 44)), decipher.final()]);
  } finally {
    key.fill(0);
  }
}

try { process.stdout.write(run()); } catch { process.exitCode = 1; }
