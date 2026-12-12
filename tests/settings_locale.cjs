const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');

const html = fs.readFileSync('Settings.html', 'utf8');
const [, script] = html.match(/<script>([\s\S]*?)<\/script>/);

async function verifyLocale(locale, expected) {
  const labels = ['title', 'test', 'save', 'libraryTool'].map(key => ({ dataset: { i18n: key } }));
  const status = {};
  const modelButton = { addEventListener() {} };
  const testButton = { addEventListener(_event, listener) { this.click = listener; } };
  const element = props => ({ addEventListener() {}, checkValidity: () => true, ...props });
  const form = {
    elements: {
      ApiUrl: element({ value: 'https://example.org/v1' }), ApiKey: element({ value: '' }), Model: element({ value: 'sample-model' }),
      Enabled: element({ checked: true }), AutoDetect: element({ checked: true }), UseLibraryTool: element({ checked: false }),
      ReasoningEffort: element({ value: '' }), SearchContextSize: element({ value: '' }),
      TimeoutSeconds: element({ value: '12' }), ClearKey: element({ checked: false }), ModelSelect: element({})
    },
    addEventListener() {},
    reportValidity: () => true
  };
  const events = {};
  const rows = [];
  let tick;
  const recent = { contains: () => false, replaceChildren() {} };
  function createElement(tag) {
    if (tag !== 'table') return element({ style: {} });
    rows.length = 0;
    return {
      style: {}, createTHead: () => ({ insertRow: () => ({ append() {} }) }),
      createTBody: () => ({ insertRow() {
        const cells = [];
        rows.push(cells);
        return { insertCell() { const cell = { style: {}, append() {} }; cells.push(cell); return cell; } };
      } })
    };
  }
  const nodes = { form, '#mcStatus': status, '#mcKeyStatus': {}, '#mcModels': modelButton, '#mcTest': testButton,
    '#mcRecent': recent, '#mcRecentLoad': { addEventListener() {} },
    '#mcClearCache': { addEventListener() {} }, '#mcRecentStatus': {} };
  const page = { querySelector: key => nodes[key], querySelectorAll: () => labels, addEventListener(name, cb) { events[name] = cb; } };
  const context = {
    setInterval(cb) { tick = cb; return 1; }, clearInterval() { tick = undefined; },
    document: { createElement, documentElement: { lang: locale }, getElementById: () => page },
    navigator: { language: 'zh-TW' },
    ApiClient: {
      getUrl: path => path,
      ajax: async () => { throw { json: async () => ({ error: '繁中提示', errorHans: '简中提示', errorEn: 'English message' }) }; }
    }
  };
  vm.runInNewContext(script, context);
  assert.deepEqual(labels.map(label => label.textContent), expected.labels);
  assert.equal(page.lang, expected.language);
  await testButton.click({ currentTarget: testButton });
  assert.equal(status.textContent, expected.error);
  const entry = { time: new Date().toISOString(), clue: 'example', route: 'web', state: 'running',
    clientState: 'waiting', cached: false, milliseconds: 1200, matches: null };
  context.ApiClient.ajax = async ({ url }) => url.endsWith('/Recent') ? [entry] : {};
  events.pageshow();
  await new Promise(resolve => setImmediate(resolve));
  const [pending, timeout, cache] = {
    en: ['Not matched yet', 'Likely timed out', 'Hit'],
    'zh-Hant': ['尚未配對', '疑似逾時', '命中'],
    'zh-Hans': ['尚未匹配', '疑似超时', '命中']
  }[expected.language];
  assert.equal(rows[0][6].textContent, pending);
  Object.assign(entry, { state: 'done', clientState: 'timeout', candidates: ['Verified title'] });
  await tick();
  assert.deepEqual(rows[0].slice(4, 8).map(c => c.textContent), ['Verified title', '1.2 s', pending, timeout]);
  Object.assign(entry, { clientState: 'returned', matches: 0, cached: true });
  await tick();
  assert.equal(rows[0][5].textContent, '—');
  assert.equal(rows[0][6].textContent, '0');
  assert.equal(rows[0][8].textContent, cache);
  events.pagehide();
  assert.equal(tick, undefined);
}

async function main() {
  const english = { language: 'en', labels: ['Media Clue', 'Test web search', 'Save', 'Let AI search the library (Function Calling)'], error: 'English message' };
  await verifyLocale('en-US', english);
  await verifyLocale('fr-FR', english);
  await verifyLocale('zh-TW', { language: 'zh-Hant', labels: ['媒體線索', '測試網搜', '儲存', '允許 AI 查詢館藏（Function Calling）'], error: '繁中提示' });
  await verifyLocale('zh-CN', { language: 'zh-Hans', labels: ['媒体线索', '测试网页搜索', '保存', '允许 AI 查询媒体库（Function Calling）'], error: '简中提示' });
}

main().catch(error => { console.error(error); process.exitCode = 1; });
