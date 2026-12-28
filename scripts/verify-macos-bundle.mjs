import fs from 'node:fs';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { inflateRawSync } from 'node:zlib';

// Audit the documented Apple CodeDirectory page hashes and the .NET single-file
// manifest. This is a cross-platform integrity check, not Gatekeeper/notarization.
const bundle = path.resolve(process.argv[2] ?? '');
let checks = 0;
function check(value, message) { if (!value) throw new Error(message); checks++; }
const digest = (data, kind = 'sha256') => createHash(kind).update(data).digest();
const hashName = { 1: 'sha1', 2: 'sha256', 3: 'sha256', 4: 'sha384' };
const info = fs.readFileSync(path.join(bundle, 'Contents/Info.plist'));
const resources = fs.readFileSync(path.join(bundle, 'Contents/_CodeSignature/CodeResources'));
check(info.includes(Buffer.from('<string>arm64</string>')), 'Apple Silicon bundle metadata missing');

function slices(bytes) {
 const magic = bytes.readUInt32BE(0);
 if (magic === 0xcafebabe) {
  const count = bytes.readUInt32BE(4), all = [];
  for (let i = 0; i < count; i++) { const offset = bytes.readUInt32BE(8 + i * 20 + 8), size = bytes.readUInt32BE(8 + i * 20 + 12); all.push(bytes.subarray(offset, offset + size)); }
  return all;
 }
 return [bytes];
}
function verifyMach(bytes, name, main = false) {
 for (const slice of slices(bytes)) {
  check(slice.readUInt32LE(0) === 0xfeedfacf, `${name}: not 64-bit Mach-O`);
  const cpu = slice.readUInt32LE(4);
  if (main) check(cpu === 0x0100000c, 'Main executable must be arm64');
  let commandOffset = 32, signature = null;
  for (let i = 0; i < slice.readUInt32LE(16); i++) {
   const command = slice.readUInt32LE(commandOffset), size = slice.readUInt32LE(commandOffset + 4);
   check(size >= 8 && commandOffset + size <= slice.length, 'Invalid load command');
   if (command === 0x1d) { const offset = slice.readUInt32LE(commandOffset + 8), size = slice.readUInt32LE(commandOffset + 12); signature = slice.subarray(offset, offset + size); }
   commandOffset += size;
  }
  check(signature?.readUInt32BE(0) === 0xfade0cc0, `${name}: missing embedded signature`);
  const blobs = new Map();
  for (let i = 0; i < signature.readUInt32BE(8); i++) {
   const slot = signature.readUInt32BE(12 + i * 8), offset = signature.readUInt32BE(16 + i * 8);
   blobs.set(slot, signature.subarray(offset, offset + signature.readUInt32BE(offset + 4)));
  }
  const directories = [...blobs.values()].filter(b => b.readUInt32BE(0) === 0xfade0c02);
  check(directories.length > 0, `${name}: missing CodeDirectory`);
  for (const cd of directories) {
   const hashOffset = cd.readUInt32BE(16), specialSlots = cd.readUInt32BE(24), slots = cd.readUInt32BE(28), limit = cd.readUInt32BE(32), hashSize = cd[36], algorithm = hashName[cd[37]], page = cd[39] ? 2 ** cd[39] : limit;
   check(algorithm && limit <= slice.length && slots === Math.ceil(limit / page), `${name}: invalid CodeDirectory geometry`);
   for (let slot = 0; slot < slots; slot++) {
    const actual = digest(slice.subarray(slot * page, Math.min((slot + 1) * page, limit)), algorithm).subarray(0, hashSize);
    check(actual.equals(cd.subarray(hashOffset + slot * hashSize, hashOffset + (slot + 1) * hashSize)), `${name}: invalid code page ${slot}`);
   }
   for (let slot = 1; slot <= specialSlots; slot++) {
    const expected = cd.subarray(hashOffset - slot * hashSize, hashOffset - (slot - 1) * hashSize);
    if (expected.every(b => b === 0)) continue;
    const data = main && slot === 1 ? info : main && slot === 3 ? resources : blobs.get(slot);
    check(data && digest(data, algorithm).subarray(0, hashSize).equals(expected), `${name}: invalid special slot ${slot}`);
   }
  }
 }
}

for (const required of ['libAvaloniaNative.dylib', 'libHarfBuzzSharp.dylib', 'libSkiaSharp.dylib']) {
 check(fs.existsSync(path.join(bundle, 'Contents/MacOS', required)), 'Missing native dependency: ' + required);
}
const executable = fs.readFileSync(path.join(bundle, 'Contents/MacOS/Mint'));
verifyMach(executable, 'Mint', true);
for (const entry of fs.readdirSync(path.join(bundle, 'Contents/MacOS'))) {
 if (entry.endsWith('.dylib')) verifyMach(fs.readFileSync(path.join(bundle, 'Contents/MacOS', entry)), entry);
}
const marker = Buffer.from('8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae', 'hex');
const markerAt = executable.indexOf(marker);
check(markerAt >= 8, 'Missing .NET bundle marker');
let cursor = Number(executable.readBigUInt64LE(markerAt - 8));
const major = executable.readUInt32LE(cursor), count = executable.readUInt32LE(cursor + 8); cursor += 12;
check(major === 6 && count > 100 && count < 1000, 'Invalid .NET manifest header');
function string() { let length = 0, shift = 0, value; do { value = executable[cursor++]; length |= (value & 127) << shift; shift += 7; } while (value & 128); const text = executable.toString('utf8', cursor, cursor + length); cursor += length; return text; }
string(); cursor += 40;
const embedded = new Map();
for (let i = 0; i < count; i++) {
 const offset = Number(executable.readBigUInt64LE(cursor)), size = Number(executable.readBigUInt64LE(cursor + 8)), compressed = Number(executable.readBigUInt64LE(cursor + 16)); cursor += 25;
 const name = string();
 check(offset + (compressed || size) <= executable.length, `${name}: embedded data was damaged by signing`);
 const data = executable.subarray(offset, offset + (compressed || size));
 const original = compressed ? inflateRawSync(data) : data;
 check(original.length === size, `${name}: embedded content size mismatch`);
 embedded.set(name, original);
}
for (const name of ['Mint.dll', 'MintOtp.Core.dll', 'System.Private.CoreLib.dll', 'Mint.runtimeconfig.json', 'Mint.deps.json']) check(embedded.has(name), `Missing bundled runtime/assembly: ${name}`);
check(JSON.parse(embedded.get('Mint.deps.json')).runtimeTarget.name.includes('osx-arm64'), 'Dependencies must target osx-arm64');
console.log(`macOS bundle audit: ${checks} checks passed; ARM64 executable, ad-hoc code page hashes, metadata/resource slots, and ${count} embedded .NET entries intact.`);
