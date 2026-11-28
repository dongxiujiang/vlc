import fs from 'node:fs';
import path from 'node:path';
import { Readable } from 'node:stream';
import { pipeline } from 'node:stream/promises';
import { createHash } from 'node:crypto';

export async function download(url, destination, checksum, algorithm = 'sha256') {
  destination = path.resolve(destination);
  const tools = path.resolve('.tools') + path.sep;
  if (!destination.startsWith(tools)) throw new Error('Tool download destination must be inside project .tools');
  fs.mkdirSync(path.dirname(destination), { recursive: true });
  if (fs.existsSync(destination)) { console.log('Cached', path.basename(destination)); return; }
  const temporary = destination + '.partial';
  const existing = fs.existsSync(temporary) ? fs.statSync(temporary).size : 0;
  const response = await fetch(url, {
    signal: AbortSignal.timeout(900000), headers: existing ? { Range: `bytes=${existing}-` } : {}
  });
  if (!response.ok) throw new Error(`HTTP ${response.status}: ${new URL(url).hostname}`);
  const resumed = response.status === 206 && response.headers.get('content-range')?.startsWith(`bytes ${existing}-`);
  await pipeline(Readable.fromWeb(response.body), fs.createWriteStream(temporary, { flags: resumed ? 'a' : 'w' }));
  if (checksum) {
    const hash = createHash(algorithm);
    for await (const data of fs.createReadStream(temporary)) hash.update(data);
    if (hash.digest('hex').toLowerCase() !== checksum.toLowerCase()) throw new Error('Download checksum mismatch');
  }
  fs.renameSync(temporary, destination);
  console.log('Downloaded', path.basename(destination), fs.statSync(destination).size);
}

if (process.argv[1] && import.meta.url.endsWith(path.basename(process.argv[1]))) {
  await download(process.argv[2], process.argv[3], process.argv[4], process.argv[5] ?? 'sha256');
}
