import { transformAsync } from '@babel/core';
import linker from '@angular/compiler-cli/linker/babel';
import { build } from 'esbuild';
import { readdirSync, unlinkSync, readFileSync, writeFileSync, mkdirSync, copyFileSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { gzipSync } from 'node:zlib';

const read = (path) => readFileSync(path, 'utf8').replaceAll('\r\n', '\n');
const lock = read('package-lock.json');
const hash = (data) => createHash('sha256').update(data).digest('hex');
if (hash(lock) !== 'ce5eb06a9ab527d19f903f981c880407f726b836251a74e8f78c59937e309237')
  throw Error(
    'Review the changed dependency graph, bundled licences and integrity hashes before updating the lock digest.',
  );
for (const [name, pkg] of Object.entries(JSON.parse(lock).packages)) {
  if (name && (!pkg.integrity || !['MIT', 'Apache-2.0', 'ISC', '0BSD', 'CC-BY-4.0'].includes(pkg.license)))
    throw Error('Review required for ' + name);
}

const outdir = '../src/HearthSearch.Api/wwwroot';
mkdirSync(outdir, { recursive: true });
for (const file of readdirSync(outdir)) {
  if (/^(chunk|admin)-[A-Z0-9]{8}\.js$/.test(file)) unlinkSync(outdir + '/' + file);
}
const write = (name, data) => writeFileSync(outdir + '/' + name, data);
const prototype = read('../docs/design/hearth-search.html');
const fonts = [
  ['Plus Jakarta Sans', '89b3fb38aa0d275d7a731d0d817a4f1622b316b4d7fbdedcf02ee9099ff68bc8'],
  ['Instrument Sans', 'b24f1812584816958afcf22e22d08e44318c5e51651e25d2438efdde389b33b1'],
  ['Geist Mono', 'd00e590b8eb3a59acc329b2d044fd143ae935090b7da33199ebee27cc7de8196'],
];
let css = read('../assets/branding/hearth-search-theme.css');
for (const [family, digest] of fonts) {
  const bytes = Buffer.from(
    prototype.split('font-family:"' + family + '";src:url(data:font/ttf;base64,')[1].split(')')[0],
    'base64',
  );
  if (hash(bytes) !== digest) throw Error('Review font: ' + family);
  const file = family.replaceAll(' ', '') + '.ttf';
  write(file, bytes);
  css +=
    '@font-face{font-family:"' + family + '";src:url(' + file + ');font-weight:100 900;font-display:swap}\n';
}
write('style.css', css + read('style.css'));
copyFileSync('../assets/branding/hearth-search-icon.png', outdir + '/icon.png');
copyFileSync('index.html', outdir + '/index.html');
const notices = ['@angular/core/LICENSE', 'rxjs/LICENSE.txt', 'tslib/LICENSE.txt'].map((path) =>
  read('node_modules/' + path),
);
notices.push(
  prototype
    .split('<template id=licenses>')[1]
    .split('</template>')[0]
    .replaceAll('&lt;', '<')
    .replaceAll('&gt;', '>')
    .replaceAll('&amp;', '&'),
);
write('notices.txt', notices.join('\n\n'));
const bundle = await build({
  metafile: true,
  plugins: [
    {
      name: 'angular-linker',
      setup(builder) {
        builder.onLoad({ filter: /[\\/]@angular[\\/].*\.mjs$/ }, async ({ path }) => {
          const source = read(path);
          if (!source.includes('ngDeclare')) return;
          const result = await transformAsync(source, {
            filename: path,
            configFile: false,
            babelrc: false,
            plugins: [linker],
          });
          return { contents: result.code, loader: 'js' };
        });
      },
    },
  ],
  entryPoints: ['.compiled/main.js'],
  outdir,
  bundle: true,
  splitting: true,
  format: 'esm',
  minify: true,
  target: 'es2022',
  define: { ngDevMode: 'false', ngJitMode: 'false' },
  legalComments: 'eof',
  logLevel: 'info',
});
for (const path of Object.keys(bundle.metafile.outputs))
  console.log(path, gzipSync(read(path)).length, 'gzip bytes');
