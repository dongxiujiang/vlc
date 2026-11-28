// Parallel, checked range download into the project-local tool cache.
import fs from 'node:fs';
import path from 'node:path';
import { createHash } from 'node:crypto';
const [url, output, totalText, expectedHash, algorithm = 'sha256'] = process.argv.slice(2);
const destination = path.resolve(output), total = Number(totalText);
if (!destination.startsWith(path.resolve('.tools') + path.sep) || !Number.isSafeInteger(total) || total < 1) throw new Error('Invalid tool-cache destination or size');
if (fs.existsSync(destination)) { console.log('Cached', output); process.exit(0); }
const prefix = destination + '.partial', prefixSize = fs.existsSync(prefix) ? fs.statSync(prefix).size : 0;
if (prefixSize > total) throw new Error('Partial download exceeds expected size');
const parts = destination + '.parts'; fs.mkdirSync(parts, { recursive: true });
const ranges = []; const chunk = 4 * 1024 * 1024;
for (let start = prefixSize; start < total; start += chunk) ranges.push({start, end: Math.min(total - 1, start + chunk - 1)});
let done = prefixSize;
async function worker() {
  while (ranges.length) {
    const {start, end} = ranges.shift(); const file = path.join(parts, `${start}-${end}`);
    if (fs.existsSync(file) && fs.statSync(file).size === end - start + 1) { done += end - start + 1; continue; }
    for (let retry = 0; ; retry++) {
      try {
        const response = await fetch(url, { headers: { Range: `bytes=${start}-${end}`, 'Accept-Encoding': 'identity' }, signal: AbortSignal.timeout(60000) });
        if (response.status !== 206 || response.headers.get('content-range') !== `bytes ${start}-${end}/${total}`) throw new Error(`Unexpected range response: ${response.status} ${response.headers.get('content-range')}`);
        const bytes = Buffer.from(await response.arrayBuffer());
        if (bytes.length !== end - start + 1) throw new Error('Incomplete range');
        fs.writeFileSync(file, bytes); done += bytes.length;
        console.log(path.basename(destination), `${(done / total * 100).toFixed(0)}%`); break;
      } catch (error) { if (retry >= 3) throw error; }
    }
  }
}
await Promise.all(Array.from({length: 6}, worker));
const merged = destination + '.verified-partial'; const handle = fs.openSync(merged, 'w'); const hash = createHash(algorithm);
try {
  if (prefixSize) for await (const bytes of fs.createReadStream(prefix)) { fs.writeSync(handle, bytes); hash.update(bytes); }
  for (let start = prefixSize; start < total; start += chunk) {
    const bytes = fs.readFileSync(path.join(parts, `${start}-${Math.min(total - 1, start + chunk - 1)}`)); fs.writeSync(handle, bytes); hash.update(bytes);
  }
} finally { fs.closeSync(handle); }
const actual = hash.digest('hex');
if (expectedHash && actual.toLowerCase() !== expectedHash.toLowerCase()) throw new Error('Archive checksum mismatch');
fs.renameSync(merged, destination); console.log('Verified', output, total, actual);
