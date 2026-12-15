// Real settings UI and Fluent controls, isolated from credentials and external AI services.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import fs from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright';
import axe from 'axe-core';

const root = fileURLToPath(new URL('../src/VideoCreator.App/wwwroot/', import.meta.url));
const languages = ['ja', 'en', 'zh-CN', 'ko'];
const languageNames = ['日本語', 'English', '简体中文', '한국어'];
const luminance = color => {
  const channels = color.match(/\d+(?:\.\d+)?/g).slice(0, 3).map(Number).map(value => {
    const channel = value / 255;
    return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4;
  });
  return channels[0] * 0.2126 + channels[1] * 0.7152 + channels[2] * 0.0722;
};
const contrast = (foreground, background) => {
  const values = [luminance(foreground), luminance(background)].sort((a, b) => b - a);
  return (values[0] + 0.05) / (values[1] + 0.05);
};
const checkHeaderLayout = async (page, width) => {
  await page.setViewportSize({ width, height: 1000 });
  const layout = await page.locator('.appbar').evaluate(header => {
    const rect = element => {
      const { left, right, top, bottom, width, height } = element.getBoundingClientRect();
      return { left, right, top, bottom, width, height };
    };
    return {
      overflow: header.scrollWidth - header.clientWidth,
      controls: [...header.querySelectorAll('.brand, .appbar-sub, #provider, .ui-language, #settings-btn')].map(rect),
      buttons: [...header.querySelectorAll('#ui-language [data-language]')].map(element => ({
        ...rect(element), clipped: element.scrollWidth > element.clientWidth + 1 || element.scrollHeight > element.clientHeight + 1,
      })),
    };
  });
  assert.ok(layout.overflow <= 1, `${width}px: header does not overflow`);
  assert.ok(layout.controls.every(r => r.left >= -1 && r.right <= width + 1), `${width}px: header controls remain visible`);
  assert.ok(layout.controls.every((a, i) => !a.width || !a.height || layout.controls.slice(i + 1).every(b =>
    !b.width || !b.height || a.right <= b.left + 1 || b.right <= a.left + 1 || a.bottom <= b.top + 1 || b.bottom <= a.top + 1)), `${width}px: header controls do not overlap`);
  assert.equal(layout.buttons.length, 4);
  assert.ok(layout.buttons.every(r => r.width >= (width <= 700 ? 44 : 24) && r.height >= (width <= 700 ? 44 : 24) && !r.clipped), `${width}px: readable, usable targets`);
  assert.ok(layout.buttons.every(r => Math.abs(r.top - layout.buttons[0].top) < 1), `${width}px: one row of languages`);
  assert.ok(layout.buttons.every((r, i) => i === 0 || r.left >= layout.buttons[i - 1].right - 1), `${width}px: targets do not overlap`);
};
const server = createServer(async (request, response) => {
  const file = path.resolve(root, `.${new URL(request.url, 'http://localhost').pathname.replace(/\/$/, '/index.html')}`);
  if (!file.startsWith(root)) { response.writeHead(403); response.end(); return; }
  try {
    const data = await fs.readFile(file);
    response.writeHead(200, {
      'Content-Type': { '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml', '.html': 'text/html' }[path.extname(file)] ?? 'application/octet-stream',
    });
    response.end(data);
  } catch (error) {
    response.writeHead(error.code === 'ENOENT' ? 404 : 500);
    response.end(error.message);
  }
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
let browser;
try {
  browser = await chromium.launch({ channel: 'msedge', headless: true });
  for (const language of languages) {
    const page = await browser.newPage({ viewport: { width: 1280, height: 1000 } });
    await page.addInitScript(() => localStorage.setItem('vc.help.tourSeen', '1'));
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    const settings = {
      llm_provider: 'none', secret_protection: 'dpapi', copilot_cli: 'fixture', azure_configured: false, azure_deployment: 'fixture',
      foundry: { source: 'none', auth: 'entra' },
      copilot: { source: 'none', auth: 'user', model: 'fixture' },
    };
    const writes = [];
    const apiFixture = async route => {
      const request = route.request(), url = new URL(request.url());
      if (request.method() === 'PUT' && url.pathname === '/api/settings') {
        Object.assign(settings, request.postDataJSON());
        writes.push(request.postDataJSON());
      }
      if (url.pathname.startsWith('/api/settings/drafts/')) return route.fulfill({ json: request.postDataJSON() ?? {} });
      if (url.pathname === '/api/activity/events') return route.fulfill({ status: 200, headers: { 'Content-Type': 'text/event-stream' }, body: `data: ${JSON.stringify({ version: 1, busy: 0, items: [] })}\n\n` });
      if (url.pathname === '/api/settings/ai/copilot/test') {
        writes.push(request.postDataJSON());
        return route.fulfill({ json: { ok: true, steps: [] } });
      }
      const fixtures = {
        '/api/settings': settings,
        '/api/health': { version: 'test', informational_version: 'fixture', missing_filters: [], presets: 0, llm_provider: settings.llm_provider, asr: 'none' },
        '/api/projects': [],
        '/api/settings/projects-dir': { source: 'default', path: 'C:\\Videos', projects: 0 },
        '/api/settings/drafts': {},
        '/api/settings/background': { autostart: { supported: false }, log_dir: null },
        '/api/settings/ai/copilot/models': {
          account: { authenticated: true, login: 'fixture' },
          models: [
            { id: 'fixture', name: 'Fixture', reasoning_efforts: ['low', 'medium', 'high'], default_reasoning_effort: 'medium', default_context_tokens: 200000, long_context_tokens: 1000000, prices: { input: 2 }, long_context_prices: { input: 20 } },
            { id: 'fixed', name: 'Fixed', reasoning_efforts: [], default_context_tokens: 200000 },
          ],
        },
      };
      if (!(url.pathname in fixtures)) {
        errors.push(`Unexpected API request: ${request.method()} ${url.pathname}`);
        return route.fulfill({ status: 404, json: {} });
      }
      return route.fulfill({ json: fixtures[url.pathname] });
    };
    await page.route('**/api/**', apiFixture);
    await page.goto(`http://127.0.0.1:${server.address().port}`);
    const languageButton = page.locator(`#ui-language [data-language="${language}"]`);
    const waitForLanguage = value => page.waitForFunction(locale => document.documentElement.lang === locale && [...document.querySelectorAll('#ui-language [data-language]')].every(button => !button.disabled), value);
    await languageButton.click();
    await waitForLanguage(language);
    const group = page.locator('.ui-language-toggle');
    const label = await page.locator('#ui-language-label').textContent();
    assert.equal(await page.getByRole('radiogroup', { name: label }).count(), 1, `${language}: localized group name`);
    assert.deepEqual(await group.getByRole('radio').allTextContents(), languageNames);
    assert.deepEqual(await group.getByRole('radio').evaluateAll(radios => radios.map(r => r.lang)), languages);
    assert.equal(await group.getByRole('radio', { checked: true }).getAttribute('data-language'), language);
    assert.equal(await group.locator('[tabindex="0"]').count(), 1, `${language}: one tab stop`);

    const languageCdp = await page.context().newCDPSession(page);
    const { nodes: languageTree } = await languageCdp.send('Accessibility.getFullAXTree');
    const languageGroup = languageTree.find(node => !node.ignored && node.role?.value === 'radiogroup' && node.name?.value === label);
    const languageRadios = languageTree.filter(node => !node.ignored && languageGroup?.childIds?.includes(node.nodeId) && node.role?.value === 'radio');
    assert.equal(languageRadios.length, 4, `${language}: all options exposed in the accessibility tree`);
    assert.deepEqual(languageRadios.map(node => node.name?.value), languageNames);
    assert.equal(languageRadios.filter(node => node.properties?.some(p => p.name === 'checked' && p.value.value === 'true')).length, 1);
    await languageCdp.detach();

    await page.locator('.brand').focus();
    await page.keyboard.press('Tab');
    assert.equal(await page.evaluate(() => document.activeElement?.id), 'settings-btn', `${language}: Tab follows the header order`);
    await page.keyboard.press('Tab');
    assert.equal(await page.evaluate(() => document.activeElement?.id), 'theme-toggle', `${language}: the theme switch follows Settings`);
    await page.keyboard.press('Tab');
    assert.equal(await page.evaluate(() => document.activeElement?.dataset.language), language, `${language}: Tab enters at selection`);
    assert.equal(await languageButton.evaluate(element => element.matches(':focus-visible')), true, `${language}: visible keyboard focus`);
    await page.keyboard.press('Tab');
    assert.equal(await page.evaluate(() => !!document.activeElement?.closest('#ui-language')), false, `${language}: Tab leaves the group`);
    await page.keyboard.press('Shift+Tab');
    const nextLanguage = languages[(languages.indexOf(language) + 1) % languages.length];
    await page.keyboard.press('ArrowRight');
    await waitForLanguage(nextLanguage);
    assert.equal(await page.evaluate(() => document.activeElement?.dataset.language), nextLanguage, `${language}: arrow focus follows selection`);
    await page.keyboard.press('ArrowLeft');
    await waitForLanguage(language);
    if (language === 'ja') {
      await page.keyboard.press('ArrowUp');
      await waitForLanguage('ko');
      await page.keyboard.press('ArrowDown');
      await waitForLanguage('ja');
      await group.locator('[data-language="en"]').focus();
      await page.keyboard.press('Space');
      await waitForLanguage('en');
      await page.keyboard.press('ArrowLeft');
      await waitForLanguage('ja');
    }
    await page.reload();
    await waitForLanguage(language);
    assert.equal(await group.getByRole('radio', { checked: true }).getAttribute('data-language'), language, `${language}: saved selection restored`);

    await page.addScriptTag({ content: axe.source });
    const brandTokens = {};
    for (const scheme of ['light', 'dark']) {
      await page.emulateMedia({ colorScheme: scheme });
      await page.waitForFunction(value => document.documentElement.dataset.theme === value && document.documentElement.dataset.uiTheme === value, scheme);
      brandTokens[scheme] = await page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--colorBrandBackground').trim());
      assert.equal(await page.locator('#theme-toggle').getAttribute('aria-checked'), String(scheme === 'dark'), `${language}: switch follows the ${scheme} OS theme`);
      await group.locator('[aria-checked="false"]').first().hover();
      const colors = await group.getByRole('radio').evaluateAll(radios => radios.map(radio => {
        const style = getComputedStyle(radio);
        const background = style.backgroundColor === 'rgba(0, 0, 0, 0)' ? getComputedStyle(radio.parentElement).backgroundColor : style.backgroundColor;
        return { foreground: style.color, background };
      }));
      assert.ok(colors.every(({ foreground, background }) => contrast(foreground, background) >= 4.5), `${language}: ${scheme} text contrast ${JSON.stringify(colors)}`);
      const violations = await page.evaluate(async () => (await axe.run(document.querySelector('#ui-language'))).violations);
      assert.deepEqual(violations.map(v => ({ id: v.id, nodes: v.nodes.map(n => n.html) })), [], `${language}: ${scheme} language selector axe`);
    }
    assert.notEqual(brandTokens.light, brandTokens.dark, `${language}: Fluent has distinct light and dark tokens`);
    // The header switch, not the OS, decides the theme Fluent components draw with.
    for (const scheme of ['light', 'dark']) {
      const chosen = scheme === 'light' ? 'dark' : 'light';
      await page.emulateMedia({ colorScheme: scheme });
      await page.waitForFunction(value => document.documentElement.dataset.uiTheme === value, scheme);
      await page.locator('#theme-toggle').click();
      await page.waitForFunction(value => document.documentElement.dataset.uiTheme === value && document.documentElement.dataset.theme === value, chosen);
      assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--colorBrandBackground').trim()), brandTokens[chosen], `${language}: Fluent follows the chosen ${chosen} theme on a ${scheme} OS`);
      assert.equal(await page.locator('#theme-toggle').getAttribute('aria-checked'), String(chosen === 'dark'), `${language}: switch state matches the ${chosen} theme`);
      await page.evaluate(() => localStorage.removeItem('vc.uiTheme'));
      await page.reload();
      await waitForLanguage(language);
    }
    for (const width of [320, 420, 421, 700, 701, 1100, 1101, 1280, 1440]) await checkHeaderLayout(page, width);
    await page.setViewportSize({ width: 320, height: 1000 });
    await page.locator('.brand').focus();
    await page.keyboard.press('Tab');
    assert.equal(await page.evaluate(() => document.activeElement?.id), 'settings-btn', `${language}: narrow header focus order`);
    await page.keyboard.press('Tab');
    assert.equal(await page.evaluate(() => document.activeElement?.id), 'theme-toggle', `${language}: narrow header reaches the theme switch`);
    await page.keyboard.press('Tab');
    assert.equal(await page.evaluate(() => document.activeElement?.dataset.language), language, `${language}: narrow header reaches the selection`);
    if (language === 'ja') {
      const touchPage = await browser.newPage({ viewport: { width: 1280, height: 1000 }, hasTouch: true });
      touchPage.on('pageerror', error => errors.push(error.message));
      await touchPage.addInitScript(() => localStorage.setItem('vc.help.tourSeen', '1'));
      await touchPage.route('**/api/**', apiFixture);
      await touchPage.goto(`http://127.0.0.1:${server.address().port}`);
      await touchPage.locator('#new').waitFor();
      assert.equal(await touchPage.evaluate(() => matchMedia('(pointer: coarse)').matches), true);
      const targets = await touchPage.locator('#ui-language [data-language]').evaluateAll(buttons => buttons.map(button => {
        const { width, height } = button.getBoundingClientRect();
        return { width, height };
      }));
      assert.ok(targets.every(target => target.width >= 44 && target.height >= 44), 'coarse pointers get larger targets at desktop widths');
      await touchPage.close();
    }
    if (language === 'en') {
      const zoom = await page.addStyleTag({ content: '#ui-language, #ui-language button { font-size: 24px !important; }' });
      await checkHeaderLayout(page, 320);
      await zoom.evaluate(element => element.remove());
    }
    await page.emulateMedia({ forcedColors: 'active', reducedMotion: 'reduce' });
    const forced = await languageButton.evaluate(element => ({
      border: getComputedStyle(element).borderColor,
      indicator: getComputedStyle(element, '::after').backgroundColor,
      transition: getComputedStyle(element).transitionDuration,
    }));
    assert.notEqual(forced.border, 'rgba(0, 0, 0, 0)', `${language}: selected border in forced colors`);
    assert.notEqual(forced.indicator, 'rgba(0, 0, 0, 0)', `${language}: selected indicator in forced colors`);
    assert.equal(forced.transition, '0s', `${language}: reduced motion`);
    await page.emulateMedia({ colorScheme: 'light', forcedColors: 'none', reducedMotion: 'no-preference' });
    await page.setViewportSize({ width: 1280, height: 1000 });
    await page.reload();
    await waitForLanguage(language);
    await page.addScriptTag({ content: axe.source });
    await page.locator('#settings-btn').click();
    await page.waitForFunction(() => {
      const dialog = document.querySelector('#settings-dialog')?.shadowRoot?.querySelector('dialog');
      return dialog?.open && getComputedStyle(dialog).opacity === '1';
    });
    await page.locator('#aiCopilot').evaluate(element => { element.open = true; });
    assert.deepEqual(await page.locator('#aiFlash ~ details.setgroup > summary h3').allInnerTexts(),
      ['Microsoft Foundry', 'GitHub Copilot'], `${language}: AI connection order`);
    await page.locator('#cEffort fluent-radio').last().waitFor();
    const audit = async () => {
      await page.waitForFunction(() => [...document.querySelectorAll('#settings-body fluent-button')].every(button => button.getAnimations().every(animation => animation.playState === 'finished')));
      const violations = await page.evaluate(async () => (await axe.run(document.querySelector('#settings-body'))).violations);
      assert.deepEqual(violations.map(v => ({ id: v.id, nodes: v.nodes.map(n => n.html) })), [], `${language}: axe ${JSON.stringify(violations[0]?.nodes[0]?.any)}`);
    };
    await audit();

    // Read the browser's accessibility tree, not just component properties.
    const cdp = await page.context().newCDPSession(page);
    const { nodes } = await cdp.send('Accessibility.getFullAXTree');
    const radios = nodes.filter(node => !node.ignored && node.role?.value === 'radio');
    assert.equal(radios.length, await page.locator('#settings-body fluent-radio').count(), `${language}: all settings radios exposed`);
    assert.ok(radios.every(node => node.name?.value), `${language}: every radio has a name`);
    assert.equal(radios.filter(node => node.properties?.some(p => p.name === 'checked' && p.value.value === 'true')).length, 4);
    assert.ok(radios.some(node => node.properties?.some(p => p.name === 'disabled' && p.value.value === true)));
    await cdp.detach();

    const selectWithKeyboard = async (group, value, key) => {
      await page.locator(`#${group} fluent-radio[value="${value}"]`).focus();
      await page.keyboard.press(key);
    };
    await selectWithKeyboard('fAuth', 'entra', 'End');
    assert.equal(await page.locator('#fAuth').getByRole('radio', { checked: true }).getAttribute('value'), 'key');
    assert.equal(await page.locator('#fKeyBox').isVisible(), true);
    await page.keyboard.press('Home');
    assert.equal(await page.locator('#fEntraBox').isVisible(), true);
    await selectWithKeyboard('cAuth', 'user', 'ArrowDown');
    assert.equal(await page.locator('#cTokenBox').isVisible(), true);
    await page.keyboard.press('ArrowUp');
    assert.equal(await page.locator('#cTokenBox').isVisible(), false);
    await page.locator('#cLoad').click();
    await page.waitForFunction(() => document.querySelectorAll('#cModel option').length === 3);

    await selectWithKeyboard('cEffort', 'low', 'ArrowRight');
    assert.equal(await page.locator('#cEffort').getByRole('radio', { checked: true }).getAttribute('value'), 'medium');
    assert.equal(await page.locator('#cPrices dd').first().textContent(), '2');
    await selectWithKeyboard('cTier', 'default', 'ArrowRight');
    await page.waitForFunction(() => document.querySelector('#cTier fluent-radio[value="long_context"]')?.ariaChecked === 'true');
    assert.equal(await page.locator('#cTier fluent-radio[value="long_context"]').evaluate(element => document.activeElement === element), true);
    assert.equal(await page.locator('#cPrices dd').first().textContent(), '20');
    await page.locator('#cTest').click();
    await page.locator('#cResult fluent-message-bar[intent=success]').waitFor();
    assert.equal(writes.at(-1).reasoning_effort, 'medium');
    assert.equal(writes.at(-1).context_tier, 'long_context');
    await audit();
    await page.locator('#cModel').selectOption('fixed');
    assert.equal(await page.locator('#cEffort').count(), 0);
    await page.locator('#cModel').selectOption('fixture');
    await page.locator('#cEffort fluent-radio').last().waitFor();
    await audit();

    await selectWithKeyboard('llm', 'none', 'ArrowUp');
    assert.equal(await page.locator('#llm').getByRole('radio', { checked: true }).getAttribute('value'), 'copilot');
    await page.keyboard.press('ArrowUp');
    assert.equal(await page.locator('#llm').getByRole('radio', { checked: true }).getAttribute('value'), 'none');
    assert.ok(!writes.some(body => body.llm_provider === 'azure-openai'), 'disabled provider skipped');
    await page.locator('#pdirMove').evaluate(group => { group.disabled = true; });
    assert.deepEqual(await page.locator('#pdirMove fluent-radio').evaluateAll(radios => radios.map(r => r.ariaDisabled)), ['true', 'true']);
    await page.locator('#pdirMove').evaluate(group => { group.disabled = false; group.value = 'keep'; });
    assert.equal(await page.locator('#pdirMove').getByRole('radio', { checked: true }).getAttribute('value'), 'keep');
    await audit();
    if (language === 'ja') {
      await page.setViewportSize({ width: 320, height: 1000 });
      await page.locator('#replay-tour').click();
      for (let i = 0; i < 4; i++) await page.locator('#vc-tour-next').click();
      assert.ok((await page.locator('#vc-tour-title').textContent()).includes('表示言語'));
      const bounds = await page.evaluate(() => {
        const target = document.querySelector('.ui-language').getBoundingClientRect();
        const spot = document.querySelector('.vc-tour-spot').getBoundingClientRect();
        return { target: { left: target.left, right: target.right, top: target.top, bottom: target.bottom }, spot: { left: spot.left, right: spot.right, top: spot.top, bottom: spot.bottom } };
      });
      assert.ok(bounds.spot.left <= bounds.target.left && bounds.spot.right >= bounds.target.right && bounds.spot.top <= bounds.target.top && bounds.spot.bottom >= bounds.target.bottom, 'tour highlights the complete language selector');
      await page.keyboard.press('Escape');
    }
    assert.deepEqual(errors, []);
    await page.close();
    console.log(`PASS ${language}: language selector, responsive layout, themes, contrast, keyboard, axe and settings radios`);
  }
} finally {
  await browser?.close();
  await new Promise(resolve => server.close(resolve));
}
