import { build } from 'esbuild';
import { Resvg } from '@resvg/resvg-js';
import { copyFile, mkdir, readFile, writeFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';

const read = (file) => readFile(new URL(file, import.meta.url), 'utf8');
const dist = new URL('./dist/', import.meta.url);
await mkdir(dist, { recursive: true });
const tokens = JSON.parse(await read('./design/tokens.json'));
const groups = ['color', 'spacing', 'radius', 'shadow', 'duration', 'easing'];
const themeTokens = groups.flatMap(group => tokens[group].tokens);
const variables = (theme, themedOnly = false) => themeTokens
  .filter(token => !themedOnly || typeof token.value !== 'string')
  .map(({ name, value }) => `--${name}: ${(typeof value === 'string' ? value : value[theme]).replace(/\{([\w-]+)\}/g, 'var(--$1)')};`)
  .join('\n');
await writeFile(new URL('tokens.css', dist),
  `:root { ${variables('dark')} --font-sans: ${tokens.type.families.sans}; }\n[data-theme="light"] { ${variables('light', true)} }`);
const css = await read('./design/bundle.css');
await writeFile(new URL('design.css', dist), css.replace(/^@import[^\r\n]*[\r\n]+/, ''));
await copyFile(new URL('index.html', import.meta.url), new URL('index.html', dist));
const icon = await read('./diskmaster.svg');
await writeFile(new URL('diskmaster.svg', dist), icon);
const sizes = [16, 24, 32, 48, 64, 128, 256];
const header = Buffer.alloc(6 + 16 * sizes.length);
header.writeUInt16LE(1, 2);
header.writeUInt16LE(sizes.length, 4);
let offset = header.length;
const frames = sizes.map((size, index) => {
  const png = new Resvg(icon, { fitTo: { mode: 'width', value: size } }).render().asPng();
  const entry = 6 + index * 16;
  header[entry] = header[entry + 1] = size % 256;
  header.writeUInt16LE(1, entry + 4);
  header.writeUInt16LE(32, entry + 6);
  header.writeUInt32LE(png.length, entry + 8);
  header.writeUInt32LE(offset, entry + 12);
  offset += png.length;
  return png;
});
await writeFile(new URL('diskmaster.ico', dist), Buffer.concat([header, ...frames]));
await build({
  entryPoints: ['app.jsx'],
  absWorkingDir: fileURLToPath(new URL('.', import.meta.url)),
  outdir: 'dist',
  bundle: true,
  minify: true,
  legalComments: 'linked',
  loader: { '.woff2': 'file' }
});
await mkdir(new URL('licenses/', dist), { recursive: true });
for (const [name, file] of Object.entries({
  react: 'react/LICENSE',
  'react-dom': 'react-dom/LICENSE',
  lucide: 'lucide-react/LICENSE',
  inter: '@fontsource-variable/inter/LICENSE'
})) {
  await copyFile(new URL('node_modules/' + file, import.meta.url), new URL('licenses/' + name + '.txt', dist));
}
