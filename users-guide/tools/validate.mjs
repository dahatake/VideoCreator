import { chromium } from '../../ui/node_modules/playwright/index.mjs';
import { readFileSync, readdirSync } from 'node:fs';
import { dirname, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { verifyLocalizedDocs } from '../../scripts/verify-localized-docs.mjs';

const guide = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const { files, links } = verifyLocalizedDocs();
const errors = [];
const imageDirectories = ['images', ...['en', 'ko', 'zh-CN'].map(language => `${language}/images`)];
const images = imageDirectories.flatMap(directory => readdirSync(resolve(guide, directory))
  .map(name => resolve(guide, directory, name)));
if (images.some(file => !file.endsWith('.svg'))) errors.push('All guide figures must be SVG.');
const browser = await chromium.launch({ channel: 'msedge', headless: true });
try {
  const page = await browser.newPage({ viewport: { width: 1440, height: 1000 } });
  for (const file of images.filter(file => file.endsWith('.svg'))) {
    const name = relative(guide, file);
    const svg = readFileSync(file, 'utf8');
    const problems = await page.evaluate(source => {
      const doc = new DOMParser().parseFromString(source, 'image/svg+xml');
      const root = doc.documentElement;
      const problems = [];
      if (doc.querySelector('parsererror') || root.localName !== 'svg') return ['Malformed SVG XML'];
      if (!root.getAttribute('viewBox') || !root.querySelector('title') || !root.querySelector('desc'))
        problems.push('Missing viewBox/title/description');
      if (root.querySelector('script, foreignObject')) problems.push('Unexpected active content');
      for (const element of root.querySelectorAll('[href]')) {
        const href = element.getAttribute('href');
        if (!href.startsWith('#') && !href.startsWith('data:image/png;base64,')) problems.push(`External resource: ${href}`);
      }
      return problems;
    }, svg);
    for (const problem of problems) errors.push(`${name}: ${problem}`);
    for (const match of svg.matchAll(/href="data:image\/png;base64,([^"]+)"/g)) {
      const png = Buffer.from(match[1], 'base64');
      if (png.length < 24 || png.subarray(0, 8).toString('hex') !== '89504e470d0a1a0a' ||
          png.readUInt32BE(16) === 0 || png.readUInt32BE(20) === 0) errors.push(`${name}: invalid embedded PNG`);
    }
    await page.setContent(svg);
    await page.evaluate(async () => {
      await document.fonts.ready;
      await Promise.all([...document.images].map(image => image.decode()));
    });
    const clipped = await page.evaluate(() => {
      const root = document.querySelector('svg');
      const box = root.viewBox.baseVal;
      return [...root.querySelectorAll('text')].filter(text => {
        const b = text.getBBox();
        return b.x < box.x || b.y < box.y || b.x + b.width > box.x + box.width || b.y + b.height > box.y + box.height;
      }).map(text => text.textContent);
    });
    if (clipped.length) errors.push(`${name}: text outside viewBox: ${clipped.join('; ')}`);
    await page.locator('svg').screenshot();
    console.log(`SVG OK: ${name}`);
  }
} finally {
  await browser.close();
}
if (errors.length) {
  console.error(errors.join('\n'));
  process.exitCode = 1;
} else {
  console.log(`PASS: ${files.length} Markdown files, ${links} local links/anchors, ${images.length} SVG figures; XML, PNG payloads, text bounds and browser rendering verified.`);
}
