// Verify the complete static UI tree copied by the build and publish targets.
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

function assetPaths(root, label) {
  const files = [];
  function visit(relative) {
    for (const entry of fs.readdirSync(path.join(root, relative), { withFileTypes: true })) {
      const child = path.join(relative, entry.name);
      if (entry.isDirectory()) visit(child);
      else {
        assert.ok(entry.isFile(), `${label}: non-regular asset ${child}`);
        files.push(child);
      }
    }
  }
  visit('');
  return files.sort();
}

function verifyWebAssets(source, output, label) {
  const expected = assetPaths(source, 'source');
  const actual = assetPaths(output, label);
  assert.ok(expected.length, 'Source UI tree is empty');
  const expectedSet = new Set(expected);
  const actualSet = new Set(actual);
  const missing = expected.filter(file => !actualSet.has(file));
  const extra = actual.filter(file => !expectedSet.has(file));
  assert.ok(!missing.length && !extra.length,
    `${label}: asset inventory mismatch; missing: ${missing.join(', ') || 'none'}; extra: ${extra.join(', ') || 'none'}`);
  for (const file of expected) {
    assert.ok(fs.readFileSync(path.join(source, file)).equals(fs.readFileSync(path.join(output, file))),
      `${label}: asset content mismatch: ${file}`);
  }
  return expected.length;
}

// These four pages are served directly. Comparing copies alone cannot detect
// an asset that was accidentally removed from the source as well as the copies.
function verifyWebEntrypoints(source) {
  const pages = ['index.html', 'login.html', 'setup.html', 'hud.html'];
  const assets = new Set(assetPaths(source, 'source').map(file => file.split(path.sep).join('/')));
  const checked = new Set();
  for (const page of pages) {
    assert.ok(assets.has(page), `Missing UI entrypoint: ${page}`);
    const html = fs.readFileSync(path.join(source, page), 'utf8').replace(/<!--[\s\S]*?-->/g, '');
    assert.ok(html.trim(), `Empty UI entrypoint: ${page}`);
    // The checked-in pages use literal, quoted, root-relative script/link URLs.
    // This is a source convention check, not a general HTML parser.
    for (const tag of html.matchAll(/<(script|link)\b[^>]*>/gi)) {
      const attribute = tag[1].toLowerCase() === 'script' ? 'src' : 'href';
      const match = tag[0].match(new RegExp(`\\s${attribute}\\s*=\\s*(["'])(.*?)\\1`, 'i'));
      const url = match?.[2];
      if (!url?.startsWith('/') || url.startsWith('//')) continue;
      const asset = url.slice(1).split(/[?#]/, 1)[0];
      assert.ok(assets.has(asset), `${page}: missing referenced asset ${url}`);
      if (!checked.has(asset)) {
        const file = path.join(source, asset);
        // Empty required files can otherwise pass source/output byte parity.
        const nonempty = /\.(?:js|css)$/i.test(asset)
          ? fs.readFileSync(file, 'utf8').trim().length > 0
          : fs.statSync(file).size > 0;
        assert.ok(nonempty, `${page}: empty referenced asset ${url}`);
        checked.add(asset);
      }
    }
  }
  return pages.length;
}

module.exports = { verifyWebAssets, verifyWebEntrypoints };
