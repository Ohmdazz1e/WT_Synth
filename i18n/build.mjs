import fs from 'fs';
import path from 'path';
import { fileURLToPath } from 'url';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const ROOT_DIR = path.resolve(__dirname, '..');
const LOCALES_DIR = path.join(__dirname, 'locales');

const SITE_ORIGIN = 'https://ohmdazz1e.github.io/WT_Synth';
const ASSET_VERSION = '3';
const DEFAULT_LOCALE = 'zh-CN';

const LOCALES = [
  { code: 'zh-CN', dir: '', nativeName: '简体中文', shortName: '中文' },
  { code: 'en', dir: 'en', nativeName: 'English', shortName: 'EN' },
  { code: 'ru', dir: 'ru', nativeName: 'Русский', shortName: 'RU' },
  { code: 'zh-TW', dir: 'zh-TW', nativeName: '繁體中文', shortName: '繁中' },
  { code: 'ja', dir: 'ja', nativeName: '日本語', shortName: '日本語' },
];

const FEATURE_ICONS = ['reuse-icon', 'verify-icon', 'delta-icon'];
const STRATEGY_MODES = ['smaller', 'compat', 'absolute'];
const GUIDE_TOC_IDS = [
  'prepare',
  'synthesize',
  'strategies',
  'verify',
  'migrate',
  'troubleshoot',
  'cli',
];

function escapeHtml(value) {
  return String(value)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;');
}

function escapeAttr(value) {
  return escapeHtml(value).replace(/"/g, '&quot;');
}

function assertStructure(reference, target, localeCode, keyPath = '') {
  if (reference === null) {
    if (target !== null && typeof target !== 'string') {
      throw new Error(`[${localeCode}] Expected string or null at "${keyPath}"`);
    }
    return;
  }
  if (Array.isArray(reference)) {
    if (!Array.isArray(target)) {
      throw new Error(`[${localeCode}] Expected array at "${keyPath}"`);
    }
    if (target.length !== reference.length) {
      throw new Error(
        `[${localeCode}] Array length mismatch at "${keyPath}": expected ${reference.length}, got ${target.length}`
      );
    }
    for (let i = 0; i < reference.length; i++) {
      assertStructure(reference[i], target[i], localeCode, `${keyPath}[${i}]`);
    }
    return;
  }
  if (typeof reference === 'object') {
    if (!target || typeof target !== 'object' || Array.isArray(target)) {
      throw new Error(`[${localeCode}] Expected object at "${keyPath}"`);
    }
    for (const key of Object.keys(reference)) {
      const nextPath = keyPath ? `${keyPath}.${key}` : key;
      if (!(key in target)) {
        throw new Error(`[${localeCode}] Missing key "${nextPath}"`);
      }
      assertStructure(reference[key], target[key], localeCode, nextPath);
    }
    return;
  }
  if (typeof target !== typeof reference) {
    throw new Error(
      `[${localeCode}] Type mismatch at "${keyPath}": expected ${typeof reference}, got ${typeof target}`
    );
  }
  if (typeof target === 'string' && target.trim().length === 0) {
    throw new Error(`[${localeCode}] Empty string at "${keyPath}"`);
  }
}

function assetPrefix(localeMeta) {
  return localeMeta.dir ? '../' : './';
}

function pageCanonicalUrl(localeMeta, page) {
  const dirPart = localeMeta.dir ? `/${localeMeta.dir}` : '';
  return page === 'index'
    ? `${SITE_ORIGIN}${dirPart}/`
    : `${SITE_ORIGIN}${dirPart}/guide.html`;
}

function langRelativeHref(fromMeta, toMeta, page) {
  const filePart = page === 'index' ? '' : 'guide.html';
  if (fromMeta.code === toMeta.code) {
    return filePart ? `./${filePart}` : './';
  }
  const up = fromMeta.dir ? '../' : './';
  const targetDir = toMeta.dir ? `${toMeta.dir}/` : '';
  return `${up}${targetDir}${filePart}`;
}

function renderAlternateLinks(localeMeta, page) {
  const lines = [
    `  <link rel="canonical" href="${escapeAttr(pageCanonicalUrl(localeMeta, page))}">`,
  ];
  for (const item of LOCALES) {
    lines.push(
      `  <link rel="alternate" hreflang="${escapeAttr(item.code)}" href="${escapeAttr(pageCanonicalUrl(item, page))}">`
    );
  }
  const defaultMeta = LOCALES.find((item) => item.code === DEFAULT_LOCALE);
  lines.push(
    `  <link rel="alternate" hreflang="x-default" href="${escapeAttr(pageCanonicalUrl(defaultMeta, page))}">`
  );
  return lines.join('\n');
}

function renderAutoRedirectScript() {
  const subLangs = LOCALES.filter((item) => item.dir)
    .map((item) => `'${item.code}':1`)
    .join(',');
  return [
    '  <script>',
    '    (function () {',
    "      var storageKey = 'wtsynth_lang';",
    `      var subLangs = { ${subLangs} };`,
    "      var saved = '';",
    '      try {',
    "        saved = localStorage.getItem(storageKey) || '';",
    '      } catch (e) {}',
    "      if (saved === 'zh-CN') return;",
    "      var targetLang = '';",
    '      if (saved && subLangs[saved]) {',
    '        targetLang = saved;',
    '      } else {',
    "        var ref = document.referrer || '';",
    '        if (ref) {',
    '          try {',
    '            var refUrl = new URL(ref);',
    '            if (refUrl.origin === window.location.origin) {',
    "              var basePath = window.location.pathname.replace(/[^/]*$/, '');",
    '              if (refUrl.pathname.indexOf(basePath) === 0) return;',
    '            }',
    '          } catch (e) {}',
    '        }',
    '        var list = navigator.languages && navigator.languages.length',
    '          ? navigator.languages',
    '          : (navigator.language ? [navigator.language] : []);',
    '        if (!list.length) return;',
    "        targetLang = 'en';",
    '        for (var i = 0; i < list.length; i++) {',
    "          var raw = String(list[i] || '').toLowerCase().replace(/_/g, '-');",
    '          if (!raw) continue;',
    "          if (raw === 'zh-tw' || raw === 'zh-hk' || raw === 'zh-mo' || raw.indexOf('zh-hant') === 0) {",
    "            targetLang = 'zh-TW';",
    '            break;',
    '          }',
    "          if (raw === 'zh' || raw.indexOf('zh-') === 0) {",
    "            targetLang = 'zh-CN';",
    '            break;',
    '          }',
    "          if (raw === 'en' || raw.indexOf('en-') === 0) {",
    "            targetLang = 'en';",
    '            break;',
    '          }',
    "          if (raw === 'ru' || raw.indexOf('ru-') === 0) {",
    "            targetLang = 'ru';",
    '            break;',
    '          }',
    "          if (raw === 'ja' || raw.indexOf('ja-') === 0) {",
    "            targetLang = 'ja';",
    '            break;',
    '          }',
    '        }',
    '      }',
    '      if (!targetLang || !subLangs[targetLang]) return;',
    "      var file = window.location.pathname.slice(window.location.pathname.lastIndexOf('/') + 1);",
    "      var dest = './' + targetLang + '/' + (file || '');",
    '      window.location.replace(dest + window.location.search + window.location.hash);',
    '    })();',
    '  </script>',
  ].join('\n');
}

function renderLangSwitcher(localeMeta, data, page) {
  const items = LOCALES.map((item) => {
    const href = langRelativeHref(localeMeta, item, page);
    const currentAttr = item.code === localeMeta.code ? ' aria-current="true"' : '';
    return `            <li><a href="${escapeAttr(href)}" lang="${escapeAttr(item.code)}" hreflang="${escapeAttr(item.code)}" data-lang="${escapeAttr(item.code)}"${currentAttr}>${escapeHtml(item.nativeName)}</a></li>`;
  }).join('\n');

  return [
    '        <details class="lang-switcher">',
    `          <summary aria-label="${escapeAttr(data.common.langSwitcherAria)}">`,
    '            <svg class="lang-icon" viewBox="0 0 16 16" width="15" height="15" aria-hidden="true" fill="none" stroke="currentColor" stroke-width="1.35">',
    '              <circle cx="8" cy="8" r="6.25"></circle>',
    '              <path d="M1.9 8h12.2M8 1.75c1.75 1.85 2.65 4 2.65 6.25S9.75 12.4 8 14.25M8 1.75C6.25 3.6 5.35 5.75 5.35 8s.9 4.4 2.65 6.25"></path>',
    '            </svg>',
    `            <span class="lang-label-full">${escapeHtml(localeMeta.nativeName)}</span>`,
    `            <span class="lang-label-short" aria-hidden="true">${escapeHtml(localeMeta.shortName)}</span>`,
    '            <span class="lang-caret" aria-hidden="true"></span>',
    '          </summary>',
    `          <ul class="lang-menu" aria-label="${escapeAttr(data.common.langMenuAria)}">`,
    items,
    '          </ul>',
    '        </details>',
  ].join('\n');
}

function renderHeader(localeMeta, data, page) {
  const featuresHref = page === 'index' ? '#features' : './#features';
  const faqHref = page === 'index' ? '#faq' : './#faq';
  const guideCurrent = page === 'guide' ? ' aria-current="page"' : '';
  const repoAria = data.common.repoLinkAria
    ? ` aria-label="${escapeAttr(data.common.repoLinkAria)}"`
    : '';

  return [
    '  <header class="site-header">',
    '    <div class="wrap header-inner">',
    `      <a class="brand" href="./" aria-label="${escapeAttr(data.common.brandAria)}"><span class="mark" aria-hidden="true"></span>WtSynth</a>`,
    `      <nav aria-label="${escapeAttr(data.common.navAria)}">`,
    `        <a href="${featuresHref}">${escapeHtml(data.common.navFeatures)}</a>`,
    `        <a href="./guide.html"${guideCurrent}>${escapeHtml(data.common.navGuide)}</a>`,
    `        <a href="${faqHref}">${escapeHtml(data.common.navFaq)}</a>`,
    '      </nav>',
    '      <div class="header-actions">',
    renderLangSwitcher(localeMeta, data, page),
    `        <a class="repo-link" href="https://github.com/Ohmdazz1e/WT_Synth"${repoAria}>${escapeHtml(data.common.repoLinkText)}</a>`,
    '      </div>',
    '    </div>',
    '  </header>',
  ].join('\n');
}

function renderFooter(data, page) {
  const links =
    page === 'index'
      ? [
          `<a href="./guide.html">${escapeHtml(data.common.navGuide)}</a>`,
          `<a href="https://github.com/Ohmdazz1e/WT_Synth/releases">${escapeHtml(data.common.footerReleases)}</a>`,
          `<a href="https://github.com/Ohmdazz1e/WT_Synth/issues">${escapeHtml(data.common.footerIssues)}</a>`,
          `<a href="https://github.com/Ohmdazz1e/WT_Synth/blob/main/LICENSE">${escapeHtml(data.common.footerLicense)}</a>`,
        ]
      : [
          `<a href="./">${escapeHtml(data.common.footerBackHome)}</a>`,
          `<a href="https://github.com/Ohmdazz1e/WT_Synth/releases">${escapeHtml(data.common.footerReleases)}</a>`,
          `<a href="https://github.com/Ohmdazz1e/WT_Synth/issues">${escapeHtml(data.common.footerIssues)}</a>`,
        ];

  return [
    '  <footer class="site-footer">',
    '    <div class="wrap footer-inner">',
    `      <a class="brand" href="./" aria-label="${escapeAttr(data.common.brandAria)}"><span class="mark" aria-hidden="true"></span>WtSynth</a>`,
    `      <p>${escapeHtml(data.common.footerTagline)}</p>`,
    '      <div class="footer-links">',
    ...links.map((link) => `        ${link}`),
    '      </div>',
    '    </div>',
    '  </footer>',
  ].join('\n');
}

function renderHead(localeMeta, page, title, description) {
  const prefix = assetPrefix(localeMeta);
  const lines = [
    '<!doctype html>',
    `<html lang="${escapeAttr(localeMeta.code)}">`,
    '<head>',
    '  <meta charset="utf-8">',
    '  <meta name="viewport" content="width=device-width, initial-scale=1">',
    `  <meta name="description" content="${escapeAttr(description)}">`,
    '  <meta name="theme-color" content="#0d1413">',
    `  <title>${escapeHtml(title)}</title>`,
    renderAlternateLinks(localeMeta, page),
    `  <link rel="icon" href="${prefix}icon.svg" type="image/svg+xml">`,
  ];
  if (localeMeta.code === DEFAULT_LOCALE) {
    lines.push(renderAutoRedirectScript());
  }
  lines.push(
    `  <link rel="stylesheet" href="${prefix}styles.css?v=${ASSET_VERSION}">`,
    `  <script src="${prefix}site.js?v=${ASSET_VERSION}" defer></script>`,
    '</head>'
  );
  return lines.join('\n');
}

function renderIndexPage(localeMeta, data) {
  const { home, common } = data;
  const metaList = home.hero.metaItems
    .map((item) => `<li>${escapeHtml(item)}</li>`)
    .join('');

  const modeButtons = STRATEGY_MODES.map((mode, idx) => {
    const btn = home.planCard.modes[mode];
    const pressed = idx === 0 ? 'true' : 'false';
    return `              <button type="button" data-mode="${mode}" data-description="${escapeAttr(btn.description)}" aria-pressed="${pressed}">${escapeHtml(btn.label)}</button>`;
  }).join('\n');

  const featureCards = home.features.items
    .map((item, idx) => {
      return [
        '          <article class="feature">',
        `            <span class="feature-icon ${FEATURE_ICONS[idx]}" aria-hidden="true"></span>`,
        `            <h3>${escapeHtml(item.title)}</h3>`,
        `            <p>${escapeHtml(item.description)}</p>`,
        '          </article>',
      ].join('\n');
    })
    .join('\n');

  const faqItems = home.faq.items
    .map(
      (item) =>
        `          <details><summary>${escapeHtml(item.question)}</summary><p>${item.answerHtml}</p></details>`
    )
    .join('\n');

  return [
    renderHead(localeMeta, 'index', home.title, home.metaDescription),
    '<body>',
    `  <a class="skip-link" href="#main">${escapeHtml(common.skipLink)}</a>`,
    renderHeader(localeMeta, data, 'index'),
    '',
    '  <main id="main">',
    '    <section class="hero" aria-labelledby="hero-title">',
    '      <div class="wrap hero-inner">',
    '        <div class="hero-copy">',
    `          <p class="eyebrow"><span class="eyebrow-line" aria-hidden="true"></span> ${escapeHtml(home.hero.eyebrow)}</p>`,
    `          <h1 id="hero-title">${home.hero.titleHtml}</h1>`,
    `          <p class="hero-description">${home.hero.descriptionHtml}</p>`,
    '          <div class="hero-actions">',
    `            <a class="button primary" href="https://github.com/Ohmdazz1e/WT_Synth/releases/latest">${escapeHtml(common.downloadCta)}</a>`,
    `            <a class="button secondary" href="./guide.html">${escapeHtml(home.hero.guideCta)}</a>`,
    '          </div>',
    `          <ul class="hero-meta" aria-label="${escapeAttr(home.hero.metaAria)}">`,
    `            ${metaList}`,
    '          </ul>',
    '        </div>',
    '',
    '        <div class="plan-card" id="plan-card" data-mode="smaller">',
    '          <div class="plan-heading">',
    `            <p>${escapeHtml(home.planCard.title)}</p><span>${escapeHtml(home.planCard.badge)}</span>`,
    '          </div>',
    '          <div class="plan-content">',
    `            <div class="mode-picker" role="group" aria-label="${escapeAttr(home.planCard.pickerAria)}">`,
    modeButtons,
    '            </div>',
    '            <div class="inputs" aria-hidden="true">',
    '              <div class="input local-input">',
    '                <span class="file-icon drive-icon"></span>',
    `                <div><strong>${escapeHtml(home.planCard.localTitle)}</strong><small>${escapeHtml(home.planCard.localSub)}</small></div>`,
    '              </div>',
    '              <div class="input pack-input">',
    '                <span class="file-icon pack-icon"></span>',
    `                <div><strong>${escapeHtml(home.planCard.packTitle)}</strong><small>${escapeHtml(home.planCard.packSub)}</small></div>`,
    '              </div>',
    '            </div>',
    '            <div class="flow" aria-hidden="true"><span></span></div>',
    '            <div class="plan-output">',
    '              <span class="folder-icon" aria-hidden="true"></span>',
    `              <div><strong>${escapeHtml(home.planCard.outputTitle)}</strong><small>${escapeHtml(home.planCard.outputSub)}</small></div>`,
    '            </div>',
    `            <p class="mode-description" id="mode-description" aria-live="polite">${escapeHtml(home.planCard.modes.smaller.description)}</p>`,
    '          </div>',
    '        </div>',
    '      </div>',
    '    </section>',
    '',
    '    <section class="section features" id="features" aria-labelledby="features-title">',
    '      <div class="wrap">',
    `        <p class="eyebrow">${escapeHtml(home.features.eyebrow)}</p>`,
    `        <h2 id="features-title">${escapeHtml(home.features.title)}</h2>`,
    '        <div class="feature-grid">',
    featureCards,
    '        </div>',
    '      </div>',
    '    </section>',
    '',
    '    <section class="section faq" id="faq" aria-labelledby="faq-title">',
    '      <div class="wrap faq-grid">',
    `        <div><p class="eyebrow">${escapeHtml(home.faq.eyebrow)}</p><h2 id="faq-title">${escapeHtml(home.faq.title)}</h2></div>`,
    '        <div class="questions">',
    faqItems,
    '        </div>',
    '      </div>',
    '    </section>',
    '  </main>',
    '',
    renderFooter(data, 'index'),
    '</body>',
    '</html>',
    '',
  ].join('\n');
}

function renderStepsList(steps) {
  return steps
    .map(
      (step) =>
        `            <li><h3>${escapeHtml(step.title)}</h3><p>${step.bodyHtml}</p></li>`
    )
    .join('\n');
}

function renderGuidePage(localeMeta, data) {
  const { guide, common } = data;
  const tocItems = GUIDE_TOC_IDS.map((id, idx) => {
    return `          <li><a href="#${id}">${escapeHtml(guide.toc.items[idx])}</a></li>`;
  }).join('\n');

  const guiNoticeBlock = guide.guiNoticeHtml
    ? [
        `        <p class="guide-note gui-notice">${guide.guiNoticeHtml}</p>`,
        '',
      ].join('\n')
    : '';

  const prepareItems = guide.prepare.items
    .map((item) => `            <li>${item}</li>`)
    .join('\n');

  const strategyItems = guide.strategies.items
    .map(
      (item) =>
        `            <div><dt>${escapeHtml(item.term)}</dt><dd>${item.descriptionHtml}</dd></div>`
    )
    .join('\n');

  const troubleshootItems = guide.troubleshoot.items
    .map(
      (item) =>
        `            <details><summary>${escapeHtml(item.question)}</summary><p>${item.answerHtml}</p></details>`
    )
    .join('\n');

  const copyAttrs = `data-copied-text="${escapeAttr(guide.cli.copiedStatus)}" data-copy-error-text="${escapeAttr(guide.cli.copyErrorStatus)}"`;

  return [
    renderHead(localeMeta, 'guide', guide.title, guide.metaDescription),
    '<body>',
    `  <a class="skip-link" href="#main">${escapeHtml(common.skipLink)}</a>`,
    renderHeader(localeMeta, data, 'guide'),
    '',
    '  <main id="main">',
    '    <div class="guide-header">',
    '      <div class="wrap guide-heading">',
    '        <div>',
    `          <h1>${escapeHtml(guide.header.title)}</h1>`,
    `          <p>${escapeHtml(guide.header.subtitle)}</p>`,
    '        </div>',
    `        <a class="button primary" href="https://github.com/Ohmdazz1e/WT_Synth/releases/latest">${escapeHtml(common.downloadCta)}</a>`,
    '      </div>',
    '    </div>',
    '',
    '    <div class="wrap guide-layout">',
    `      <nav class="guide-nav" aria-label="${escapeAttr(guide.toc.aria)}">`,
    `        <p>${escapeHtml(guide.toc.title)}</p>`,
    '        <ul>',
    tocItems,
    '        </ul>',
    '      </nav>',
    '',
    '      <div class="guide-body">',
    guiNoticeBlock + '        <section id="prepare" aria-labelledby="prepare-title">',
    `          <h2 id="prepare-title">${escapeHtml(guide.prepare.title)}</h2>`,
    '          <ul class="guide-list">',
    prepareItems,
    '          </ul>',
    '        </section>',
    '',
    '        <section id="synthesize" aria-labelledby="synthesize-title">',
    `          <h2 id="synthesize-title">${escapeHtml(guide.synthesize.title)}</h2>`,
    '          <ol class="steps">',
    renderStepsList(guide.synthesize.steps),
    '          </ol>',
    '        </section>',
    '',
    '        <section id="strategies" aria-labelledby="strategies-title">',
    `          <h2 id="strategies-title">${escapeHtml(guide.strategies.title)}</h2>`,
    '          <dl class="guide-options">',
    strategyItems,
    '          </dl>',
    `          <p class="guide-note">${guide.strategies.noteHtml}</p>`,
    '        </section>',
    '',
    '        <section id="verify" aria-labelledby="verify-title">',
    `          <h2 id="verify-title">${escapeHtml(guide.verify.title)}</h2>`,
    '          <ol class="steps">',
    renderStepsList(guide.verify.steps),
    '          </ol>',
    '        </section>',
    '',
    '        <section id="migrate" aria-labelledby="migrate-title">',
    `          <h2 id="migrate-title">${escapeHtml(guide.migrate.title)}</h2>`,
    '          <ol class="steps">',
    renderStepsList(guide.migrate.steps),
    '          </ol>',
    '        </section>',
    '',
    '        <section id="troubleshoot" aria-labelledby="troubleshoot-title">',
    `          <h2 id="troubleshoot-title">${escapeHtml(guide.troubleshoot.title)}</h2>`,
    '          <div class="questions guide-questions">',
    troubleshootItems,
    '          </div>',
    '        </section>',
    '',
    '        <section id="cli" aria-labelledby="cli-title">',
    `          <h2 id="cli-title">${escapeHtml(guide.cli.title)}</h2>`,
    `          <p>${guide.cli.introHtml}</p>`,
    '          <div class="code-card">',
    '            <div class="code-heading">',
    `              <h3>${escapeHtml(guide.cli.planTitle)}</h3>`,
    `              <button type="button" class="copy-button" data-copy-command="plan-command" ${copyAttrs} hidden>${escapeHtml(guide.cli.copyButton)}</button>`,
    '            </div>',
    '            <pre><code id="plan-command">.\\wt-synth.exe plan `',
    '  --donor "D:\\Games\\War Thunder" `',
    '  --pack ".\\WOP_0.9.5_OfflinePatch.wtpack" `',
    '  --target "D:\\Games\\WOP_0.9.5"</code></pre>',
    '            <div class="code-notes">',
    `              <p>${guide.cli.planNoteHtml}</p>`,
    '              <p class="copy-status" role="status"></p>',
    '            </div>',
    '          </div>',
    '          <div class="code-card">',
    '            <div class="code-heading">',
    `              <h3>${escapeHtml(guide.cli.verifyTitle)}</h3>`,
    `              <button type="button" class="copy-button" data-copy-command="verify-command" ${copyAttrs} hidden>${escapeHtml(guide.cli.copyButton)}</button>`,
    '            </div>',
    '            <pre><code id="verify-command">.\\wt-synth.exe verify `',
    '  --recipe ".\\WOP_0.9.5_OfflinePatch.wtpack" `',
    '  --target "D:\\Games\\WOP_0.9.5" `',
    '  --mode full</code></pre>',
    '            <div class="code-notes">',
    `              <p>${guide.cli.verifyNoteHtml}</p>`,
    '              <p class="copy-status" role="status"></p>',
    '            </div>',
    '          </div>',
    `          <p><a href="${escapeAttr(guide.cli.moreHref)}">${escapeHtml(guide.cli.moreText)}</a></p>`,
    '        </section>',
    '      </div>',
    '    </div>',
    '  </main>',
    '',
    renderFooter(data, 'guide'),
    '</body>',
    '</html>',
    '',
  ].join('\n');
}

function loadLocale(code) {
  const filePath = path.join(LOCALES_DIR, `${code}.json`);
  const content = fs.readFileSync(filePath, 'utf8');
  return JSON.parse(content);
}

function writeOrCheck(filePath, expectedContent, checkOnly) {
  if (checkOnly) {
    if (!fs.existsSync(filePath)) {
      throw new Error(`Missing generated file: ${path.relative(ROOT_DIR, filePath)}`);
    }
    const current = fs.readFileSync(filePath, 'utf8');
    if (current !== expectedContent) {
      throw new Error(`Out-of-date generated file: ${path.relative(ROOT_DIR, filePath)}`);
    }
    return;
  }
  fs.mkdirSync(path.dirname(filePath), { recursive: true });
  fs.writeFileSync(filePath, expectedContent, 'utf8');
}

function main() {
  const checkOnly = process.argv.includes('--check');
  const referenceData = loadLocale(DEFAULT_LOCALE);
  const loaded = new Map();

  for (const localeMeta of LOCALES) {
    const data = localeMeta.code === DEFAULT_LOCALE ? referenceData : loadLocale(localeMeta.code);
    if (localeMeta.code !== DEFAULT_LOCALE) {
      assertStructure(referenceData, data, localeMeta.code);
    }
    loaded.set(localeMeta.code, data);
  }

  let count = 0;
  for (const localeMeta of LOCALES) {
    const data = loaded.get(localeMeta.code);
    const outDir = localeMeta.dir ? path.join(ROOT_DIR, localeMeta.dir) : ROOT_DIR;
    const indexHtml = renderIndexPage(localeMeta, data);
    const guideHtml = renderGuidePage(localeMeta, data);

    writeOrCheck(path.join(outDir, 'index.html'), indexHtml, checkOnly);
    writeOrCheck(path.join(outDir, 'guide.html'), guideHtml, checkOnly);
    count += 2;
  }

  console.log(
    checkOnly
      ? `Verified ${count} generated HTML files across ${LOCALES.length} locales.`
      : `Generated ${count} HTML files across ${LOCALES.length} locales.`
  );
}

main();
