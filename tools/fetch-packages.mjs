// Project-local download helper for restricted Windows shells. Uses normal TLS verification.
// Run with Node 24+: node --use-env-proxy tools/fetch-packages.mjs package/version ...
import fs from 'node:fs';
import path from 'node:path';
import { Readable } from 'node:stream';
import { pipeline } from 'node:stream/promises';

fs.mkdirSync('.tools/nuget', { recursive: true });
let items = process.argv.slice(2);
if (items.includes('--android-workload')) {
  items = [...items.filter(i => i !== '--android-workload'), ...JSON.parse(fs.readFileSync('.tools/android-workload-packages.json', 'utf8'))];
}
async function download(item) {
  const separator = item.lastIndexOf('/');
  if (separator < 1) throw new Error('Use package/version');
  const name = item.slice(0, separator).toLowerCase();
  const version = item.slice(separator + 1).toLowerCase();
  if (!/^[a-z0-9_.-]+$/.test(name) || !/^[a-z0-9.+-]+$/.test(version)) throw new Error('Invalid package identifier');
  const destination = path.resolve('.tools/nuget', `${name}.${version}.nupkg`);
  if (fs.existsSync(destination)) { console.log('Cached', name, version); return; }
  const temporary = destination + '.partial';
  const existing = fs.existsSync(temporary) ? fs.statSync(temporary).size : 0;
  const response = await fetch(`https://api.nuget.org/v3-flatcontainer/${name}/${version}/${name}.${version}.nupkg`, {
    signal: AbortSignal.timeout(900_000), headers: existing ? { Range: `bytes=${existing}-` } : {}
  });
  if (!response.ok) throw new Error(`${name}: HTTP ${response.status}`);
  const resumed = response.status === 206 && response.headers.get('content-range')?.startsWith(`bytes ${existing}-`);
  await pipeline(Readable.fromWeb(response.body), fs.createWriteStream(temporary, { flags: resumed ? 'a' : 'w' }));
  fs.renameSync(temporary, destination);
  console.log('Downloaded', name, version, fs.statSync(destination).size);
}
async function worker() { while (items.length) await download(items.shift()); }
await Promise.all(Array.from({ length: Math.min(4, items.length) }, worker));
