import fs from 'node:fs';
import path from 'node:path';

const manifests = [];
function visit(directory) {
  for (const item of fs.readdirSync(directory, { withFileTypes: true })) {
    const full = path.join(directory, item.name);
    if (item.isDirectory()) visit(full);
    else if (item.name === 'WorkloadManifest.json') {
      const json = fs.readFileSync(full, 'utf8').replace(/^\s*\/\/.*$/gm, '').replace(/,\s*([}\]])/g, '$1');
      manifests.push(JSON.parse(json));
    }
  }
}
visit('.tools/dotnet/sdk-manifests/10.0.100');
const workloads = Object.assign({}, ...manifests.map(m => m.workloads));
const packs = Object.assign({}, ...manifests.map(m => m.packs));
const selected = new Set();
const visited = new Set();
function select(name) {
  if (visited.has(name)) return;
  visited.add(name);
  const item = workloads[name];
  if (!item) throw new Error(`Unknown workload ${name}`);
  for (const id of item.packs ?? []) selected.add(id);
  for (const parent of item.extends ?? []) select(parent);
}
select('android');
const identifiers = [...selected].map(id => {
  const pack = packs[id];
  if (!pack) throw new Error(`Unknown pack ${id}`);
  const alias = pack['alias-to'];
  const name = alias ? (alias['win-x64'] ?? alias.any) : id;
  if (!name) return null;
  return `${name}/${pack.version}`;
}).filter(Boolean);
fs.writeFileSync('.tools/android-workload-packages.json', JSON.stringify(identifiers, null, 2));
console.log(identifiers.join('\n'));
