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
      Enabled: element({ checked: true }), AutoDetect: element({ checked: true }), UseLibraryTool: element({ checked: false }), ParallelWebSearch: element({ checked: false }),
      ReasoningEffort: element({ value: '' }), SearchContextSize: element({ value: '' }),
      TimeoutSeconds: element({ value: '12' }), ClearKey: element({ checked: false }), ModelSelect: element({})
    },
    addEventListener() {},
    reportValidity: () => true
  };
  const nodes = { form, '#mcStatus': status, '#mcKeyStatus': {}, '#mcModels': modelButton, '#mcTest': testButton,
    '#mcRecent': {}, '#mcRecentLoad': { addEventListener() {} },
    '#mcClearCache': { addEventListener() {} }, '#mcRecentStatus': {} };
  const page = { querySelector: key => nodes[key], querySelectorAll: () => labels, addEventListener() {} };
  const context = {
    document: { documentElement: { lang: locale }, getElementById: () => page },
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
}

async function main() {
  const english = { language: 'en', labels: ['Media Clue', 'Test web search', 'Save', 'Let AI search the library (Function Calling)'], error: 'English message' };
  await verifyLocale('en-US', english);
  await verifyLocale('fr-FR', english);
  await verifyLocale('zh-TW', { language: 'zh-Hant', labels: ['媒體線索', '測試網搜', '儲存', '允許 AI 查詢館藏（Function Calling）'], error: '繁中提示' });
  await verifyLocale('zh-CN', { language: 'zh-Hans', labels: ['媒体线索', '测试网页搜索', '保存', '允许 AI 查询媒体库（Function Calling）'], error: '简中提示' });
}

main().catch(error => { console.error(error); process.exitCode = 1; });
