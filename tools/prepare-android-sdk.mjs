import fs from 'node:fs';
import { download } from './download.mjs';

const xml = fs.readFileSync('.tools/android-repository.xml', 'utf8');
const wanted = ['platforms;android-36', 'build-tools;36.0.0', 'platform-tools'];
const packages = [...xml.matchAll(/<remotePackage\b([^>]*)>([\s\S]*?)<\/remotePackage>/g)];
const selected = wanted.map(id => {
  const item = packages.find(p => p[1].includes(`path="${id}"`));
  if (!item) throw new Error(`Missing Android package: ${id}`);
  const archives = [...item[2].matchAll(/<archive>([\s\S]*?)<\/archive>/g)];
  const archive = archives.find(a => !a[1].includes('<host-os>') || a[1].includes('<host-os>windows</host-os>'))?.[1];
  if (!archive) throw new Error(`Missing Windows archive: ${id}`);
  const url = archive.match(/<url>([^<]+)<\/url>/)?.[1];
  const hash = archive.match(/<checksum(?:\s+type="([^"]+)")?>([^<]+)<\/checksum>/);
  return { id, url: 'https://dl.google.com/android/repository/' + url, checksum: hash?.[2], algorithm: hash?.[1] ?? 'sha1', local: `.tools/downloads/${id.split(';')[0]}.zip` };
});
const jdk = JSON.parse(fs.readFileSync('.tools/jdk-package.json', 'utf8'));
console.log(JSON.stringify(selected.map(p => ({ id:p.id,url:p.url })), null, 2));
await Promise.all([
  ...selected.map(p => download(p.url, p.local, p.checksum, p.algorithm)),
  download(jdk.link, '.tools/downloads/jdk.zip', jdk.checksum)
]);
fs.writeFileSync('.tools/android-sdk-archives.json', JSON.stringify(selected, null, 2));
