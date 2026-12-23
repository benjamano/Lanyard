# Vendored libraries

Third-party files served from Lanyard itself rather than a CDN, so a page makes no requests to another
origin and the Content-Security-Policy (Program.cs) only allows `'self'` for scripts and styles.
Each file is the unmodified copy from the library's npm package; the version is in the folder name so a
browser never keeps an old copy after an upgrade.

| Folder | Package | Files | Used by |
|---|---|---|---|
| `quill/2.0.3` | [quill@2.0.3](https://www.npmjs.com/package/quill/v/2.0.3) `dist/` | `quill.js`, `quill.core.css`, `quill.snow.css` | Rich-text editors (Blazored.TextEditor) and the chat composer, which load `quill.js` and `quill.snow.css` on demand through `Components/Editor/QuillGate.razor`. `quill.core.css` is loaded on every page from App.razor, because saved Quill HTML shown read-only (`.ql-editor`) needs it too. For example, Quill 2 bullet lists are `<ol><li data-list="bullet">` |
| `imask/7.6.1` | [imask@7.6.1](https://www.npmjs.com/package/imask/v/7.6.1) `dist/` | `imask.min.js` | Fluent UI's masked inputs (FluentNumberInput, date/time inputs) read `window.IMask`; without it they try unpkg.com, which the CSP blocks |
| `bootstrap` | Bootstrap | `dist/css` | Global stylesheet |
| `inter/5.3.0` | [@fontsource-variable/inter@5.3.0](https://www.npmjs.com/package/@fontsource-variable/inter/v/5.3.0) `files/` | `inter-latin-opsz-normal.woff2`, `inter-latin-ext-opsz-normal.woff2` | Lanyard UI's typeface, declared in `css/lanyard-ui.css` and preloaded from App.razor |
| `outfit/5.3.1` | [@fontsource-variable/outfit@5.3.1](https://www.npmjs.com/package/@fontsource-variable/outfit/v/5.3.1) `files/` | `outfit-latin-wght-normal.woff2`, `outfit-latin-ext-wght-normal.woff2` | Lanyard UI's display face, for page titles and big numbers only (`--ly-font-display`). Declared in `css/lanyard-ui.css`; the latin file is preloaded from App.razor |

SHA-256 of the vendored files:

```
f6157c72ac9b3f51cdead426335688a027b12405d9d6a4daadd38a676b2d7ff2  quill/2.0.3/quill.js
1ad491e90881eaae64cdbbc87e82613c98350907e89c00e77faa4316d92098e5  quill/2.0.3/quill.core.css
1c7948cd13aa92fac6390319bc1e5e461823da171519d3a768db56164f871636  quill/2.0.3/quill.snow.css
7fcd7b0428e446cb8fc10a9acde63838a2af5a1cf5e1d90596e326431e489610  imask/7.6.1/imask.min.js
2c295d99e26dcf357d4d01bcf270fd6924b600c9a13dd8c363ef114f4c6976fa  inter/5.3.0/inter-latin-opsz-normal.woff2
5e6d4fe9d9f4bff8b2a2469d25ab19576bb85331e22c6ed51398e16f95d56a9c  inter/5.3.0/inter-latin-ext-opsz-normal.woff2
6c18d579fd87c3776be068b762cbc83fde3acb543d49eabd3ade842eb987e887  outfit/5.3.1/outfit-latin-wght-normal.woff2
0f53d1c03b3918d744a843b5039001ee31695ca1e255e3914188df81beb461e9  outfit/5.3.1/outfit-latin-ext-wght-normal.woff2
```

To upgrade: download the package tarball (`https://registry.npmjs.org/<name>/-/<name>-<version>.tgz`),
copy the same files from `package/dist/` (plus `LICENSE`) into a new version folder, update the paths in
App.razor and QuillGate.razor and the hashes above, then delete the old folder. Fluent pins the IMask version it
expects in its own bundle (`unpkg.com/imask@x.y.z`), so check that before changing IMask.
