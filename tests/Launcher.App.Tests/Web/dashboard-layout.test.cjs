const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');

const dashboardPath = path.resolve(__dirname, '../../../src/Launcher.App/wwwroot/index.html');
const dashboard = fs.readFileSync(dashboardPath, 'utf8');

function cssRule(selector) {
  const escapedSelector = selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const match = dashboard.match(new RegExp(`${escapedSelector}\\s*\\{([^}]*)\\}`));
  assert.ok(match, `Expected a CSS rule for ${selector}`);
  return match[1];
}

test('settings dialog keeps actions visible while its fields scroll', () => {
  const dialog = cssRule('.settings-dialog');
  const panel = cssRule('.settings-panel');
  const form = cssRule('#teabox-settings-form');
  const body = cssRule('.settings-body');

  assert.match(dialog, /height:\s*min\(90dvh,\s*780px\)/);
  assert.match(panel, /display:\s*flex/);
  assert.match(panel, /height:\s*100%/);
  assert.match(panel, /min-height:\s*0/);
  assert.match(form, /flex-direction:\s*column/);
  assert.match(form, /min-height:\s*0/);
  assert.match(body, /flex:\s*1\s+1\s+auto/);
  assert.match(body, /min-height:\s*0/);
  assert.match(body, /overflow-y:\s*auto/);
  assert.doesNotMatch(body, /max-height:/);
});

test('masthead is titled Launcher without the LA/ mark', () => {
  const masthead = dashboard.match(/<header class="masthead">([\s\S]*?)<\/header>/)?.[1];
  assert.ok(masthead, 'Expected the dashboard masthead');
  assert.match(masthead, /<h1>Launcher<\/h1>/);
  assert.doesNotMatch(masthead, /LA\//);
  assert.match(dashboard, /<h2 id="action-heading">Project actions<\/h2>/);
});

test('footer reserves a bottom-right label for the running launcher version', () => {
  const footer = dashboard.match(/<footer class="footer">([\s\S]*?)<\/footer>/)?.[1];
  assert.ok(footer, 'Expected the dashboard footer');
  assert.match(footer, /ACTIONS ARE PROJECT-SCOPED · LAUNCH ONLY ON BUTTON CLICK/);
  assert.match(footer, /<span id="launcher-version"><\/span>/);
  assert.match(cssRule('.footer'), /display:\s*flex/);
  assert.match(cssRule('.footer'), /justify-content:\s*space-between/);
});

test('Perforce feedback has its own accessible status region near project selection', () => {
  const workspace = dashboard.match(/<section class="workspace"[\s\S]*?<\/section>/)?.[0];
  assert.ok(workspace, 'Expected the project workspace section');
  assert.match(workspace, /<p id="perforce-login-status" class="notice perforce-status" role="status" aria-live="polite"><\/p>/);
  assert.match(workspace, /<p id="perforce-latest-sync-status" class="notice perforce-sync-status" role="status" aria-live="polite">Latest synced CL: None<\/p>/);
  assert.match(dashboard, /<p id="launch-status" class="notice" role="status" aria-live="polite"><\/p>/);
});

test('footer version renderer runs after the dashboard markup is parsed', () => {
  assert.match(dashboard, /<script src="launcher-version\.js" defer><\/script>/);
});

test('dashboard exposes a fixed operation-log bar and scrollable accessible viewer', () => {
  const bar = dashboard.match(/<aside class="operation-log-bar"[\s\S]*?<\/aside>/)?.[0];
  const dialog = dashboard.match(/<dialog id="operation-log-dialog"[\s\S]*?<\/dialog>/)?.[0];

  assert.ok(bar, 'Expected a persistent bottom operation-log bar');
  assert.match(bar, /id="operation-log-open"/);
  assert.match(bar, /aria-haspopup="dialog"/);
  assert.ok(dialog, 'Expected the operation-log dialog');
  assert.match(dialog, /aria-labelledby="operation-log-title"/);
  assert.match(dialog, /id="operation-log-entries"/);
  assert.match(cssRule('.operation-log-bar'), /position:\s*fixed/);
  assert.match(cssRule('.operation-log-bar'), /bottom:\s*0/);
  assert.match(cssRule('.operation-log-entries'), /overflow-y:\s*auto/);
  assert.match(dashboard, /<script src="operation-log\.js"><\/script>/);
});

test('dashboard shows accessible indeterminate progress while an operation runs', () => {
  const progress = dashboard.match(/<div id="operation-log-progress"[\s\S]*?<\/div>/)?.[0];
  assert.ok(progress, 'Expected an operation progress indicator in the fixed bar');
  assert.match(progress, /role="progressbar"/);
  assert.match(progress, /aria-label="Operation in progress"/);
  assert.match(progress, /\bhidden\b/);
  assert.doesNotMatch(progress, /aria-valuenow/);
  assert.match(dashboard, /const runningOperation = entries\.find\(entry => entry\.status === 'Running'\)/);
  assert.match(dashboard, /operationLogProgress\.hidden = !runningOperation/);
  assert.match(dashboard, /operationLogProgress\.setAttribute\('aria-valuetext'/);
  assert.match(cssRule('.operation-log-progress-indicator'), /animation:/);
  assert.match(dashboard, /@media\s*\(prefers-reduced-motion:\s*reduce\)[\s\S]*?\.operation-log-progress-indicator\s*\{[^}]*animation:\s*none/);
});

test('activeOperationHasAccessibleViewLiveControl', () => {
  assert.match(dashboard, /viewOutputButton\.textContent = outputActive \? 'View live' : 'View output'/);
  assert.match(dashboard, /viewOutputButton\.setAttribute\('aria-expanded'/);
  assert.match(dashboard, /viewOutputButton\.setAttribute\('aria-controls'/);
  assert.match(dashboard, /No console output was captured/);
  assert.match(dashboard, /Waiting for console output/);
  assert.match(dashboard, /operationLog\.subscribeOutput/);
  assert.match(dashboard, /subscribeOperationOutput/);
});

test('live output updates are batched and routed through cached nodes', () => {
  assert.match(dashboard, /const operationOutputElements = new Map\(\)/);
  assert.match(dashboard, /window\.requestAnimationFrame\(flushOperationOutput\)/);
  assert.match(dashboard, /operationOutputElements\.get\(update\.operationId\)/);
  assert.match(dashboard, /output\.append\(document\.createTextNode\(update\.text\)\)/);
});

test('operation log Clear button sits beside Close and clears the history', () => {
  const header = dashboard.match(/<header class="operation-log-header">([\s\S]*?)<\/header>/)?.[1];
  const actions = header?.match(/<div class="operation-log-header-actions">([\s\S]*?)<\/div>/)?.[1];

  assert.ok(actions, 'Expected grouped operation-log header actions');
  assert.match(actions, /<button id="operation-log-clear" type="button">Clear<\/button>/);
  assert.match(actions, /<button id="operation-log-close" type="button">Close<\/button>/);
  assert.match(cssRule('.operation-log-header-actions'), /display:\s*flex/);
  assert.match(dashboard, /operationLogClear\.addEventListener\('click', \(\) => operationLog\.clear\(\)\)/);
});
