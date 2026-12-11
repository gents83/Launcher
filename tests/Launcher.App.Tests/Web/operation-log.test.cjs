const assert = require('node:assert/strict');
const test = require('node:test');

const { createOperationLog } = require('../../../src/Launcher.App/wwwroot/operation-log.js');

function assertCanClear(log, expected) {
  assert.equal(typeof log.canClear, 'function', 'Expected the operation log to expose canClear()');
  assert.equal(log.canClear(), expected);
}

test('operation history records results without command arguments and retains the newest entries', () => {
  let tick = 0;
  const log = createOperationLog({
    maxEntries: 2,
    now: () => new Date(Date.UTC(2026, 11, 10, 0, 0, tick++))
  });

  const firstId = log.begin({ projectName: 'Hurricane', actionName: 'Load playlist', actionType: 'TeaBoxPlaylist' });
  assert.equal(log.getEntries()[0].status, 'Running');
  assert.equal(log.complete(firstId, {
    testMode: false,
    exitCode: 0,
    standardOutput: 'Playlist completed.',
    standardError: ''
  }), true);

  const secondId = log.begin({ projectName: 'Hurricane', actionName: 'Open editor', actionType: 'Application' });
  log.complete(secondId, { testMode: false, exitCode: null });
  log.begin({ projectName: 'Rabbids', actionName: 'Build', actionType: 'Application' });

  const entries = log.getEntries();
  assert.equal(entries.length, 2);
  assert.deepEqual(entries.map(entry => entry.actionName), ['Open editor', 'Build']);
  assert.equal(entries[0].status, 'Started');
  assert.equal(Object.hasOwn(entries[0], 'arguments'), false);
});

test('P4V launch is completed after workspace automation even while P4V stays open', () => {
  const log = createOperationLog();
  const operationId = log.begin({
    projectName: 'Hurricane',
    actionName: 'Open P4V',
    actionType: 'Application'
  });

  log.complete(operationId, {
    testMode: false,
    exitCode: null,
    processId: 42,
    operationCompleted: true
  });

  const entry = log.getEntries()[0];
  assert.equal(entry.status, 'Completed');
  assert.equal(entry.outputActive, false);
  assertCanClear(log, true);
});

test('operation history records launch failures and publishes updated snapshots', () => {
  const log = createOperationLog({ now: () => new Date('2026-12-10T12:00:00.000Z') });
  const snapshots = [];
  log.subscribe(entries => snapshots.push(entries));

  const operationId = log.begin({ projectName: 'Hurricane', actionName: 'Run playlist', actionType: 'TeaBoxPlaylist' });
  assert.equal(log.fail(operationId, 'The process did not start.'), true);

  const entry = log.getEntries()[0];
  assert.equal(entry.status, 'Failed');
  assert.equal(entry.error, 'The process did not start.');
  assert.equal(entry.startedAt, '2026-12-10T12:00:00.000Z');
  assert.equal(entry.completedAt, '2026-12-10T12:00:00.000Z');
  assert.equal(snapshots.length, 3);
  assert.equal(snapshots[1][0].status, 'Running');
  assert.equal(snapshots.at(-1)[0].status, 'Failed');
  assert.equal(snapshots.at(-1).some(entry => entry.status === 'Running'), false);
});

test('completed TeaBox failures retain an exit detail and their output in the operation entry', () => {
  const log = createOperationLog();
  const operationId = log.begin({
    projectName: 'Hurricane',
    actionName: 'Load playlist',
    actionType: 'TeaBoxPlaylist'
  });

  assert.equal(log.complete(operationId, {
    testMode: false,
    exitCode: 7,
    standardOutput: 'playlist output',
    standardError: 'plugin warning'
  }), true);

  const entry = log.getEntries()[0];
  assert.equal(entry.status, 'Failed');
  assert.equal(entry.error, 'TeaBox playlist exited with code 7.');
  assert.equal(entry.exitCode, 7);
  assert.equal(entry.standardOutput, 'playlist output');
  assert.equal(entry.standardError, 'plugin warning');
});

test('canClear is false when every operation is running', () => {
  const log = createOperationLog();
  log.begin({ projectName: 'Hurricane', actionName: 'Build', actionType: 'Application' });

  assertCanClear(log, false);
});

test('canClear excludes completed entries with active output and clear retains them', () => {
  const log = createOperationLog();
  const operationId = log.begin({
    projectName: 'Hurricane',
    actionName: 'Open editor',
    actionType: 'Application'
  });
  log.complete(operationId, { testMode: false, exitCode: null, processId: 42 });

  assertCanClear(log, false);
  log.clear();
  assert.equal(log.getEntries().length, 1);
  assert.equal(log.getEntries()[0].outputActive, true);

  assert.equal(log.finishOutput(operationId), true);
  assertCanClear(log, true);
});

test('canClear is true when a completed entry has no active output', () => {
  const log = createOperationLog();
  const operationId = log.begin({
    projectName: 'Hurricane',
    actionName: 'Load playlist',
    actionType: 'TeaBoxPlaylist'
  });
  log.complete(operationId, { testMode: false, exitCode: 0 });

  assertCanClear(log, true);
});

test('canClear allows clearing completed entries while preserving running entries', () => {
  const log = createOperationLog();
  const completedId = log.begin({
    projectName: 'Hurricane',
    actionName: 'Load playlist',
    actionType: 'TeaBoxPlaylist'
  });
  log.complete(completedId, { testMode: false, exitCode: 0 });
  const runningId = log.begin({ projectName: 'Hurricane', actionName: 'Build', actionType: 'Application' });

  assertCanClear(log, true);
  log.clear();
  assert.deepEqual(log.getEntries().map(entry => entry.id), [runningId]);
});

test('appendOutputUpdatesMatchingStreamAndCapsIndependently', () => {
  const log = createOperationLog();
  const firstId = log.begin({ projectName: 'Hurricane', actionName: 'Build', actionType: 'Application' });
  const secondId = log.begin({ projectName: 'Hurricane', actionName: 'Run playlist', actionType: 'TeaBoxPlaylist' });
  const outputUpdates = [];
  const unsubscribe = log.subscribeOutput(update => outputUpdates.push(update));

  assert.equal(log.appendOutput(firstId, 'standardOutput', 'x'.repeat(33_000)), true);
  assert.equal(log.appendOutput(firstId, 'standardError', 'application warning'), true);
  assert.equal(log.appendOutput(secondId, 'standardOutput', 'playlist started'), true);

  const [first, second] = log.getEntries();
  assert.equal(first.standardOutput.length, 32_768);
  assert.ok(first.standardOutput.endsWith('[output truncated]'));
  assert.equal(first.standardError, 'application warning');
  assert.equal(second.standardOutput, 'playlist started');
  assert.equal(second.standardError, '');
  assert.deepEqual(outputUpdates.map(update => [update.operationId, update.stream]), [
    [firstId, 'standardOutput'],
    [firstId, 'standardError'],
    [secondId, 'standardOutput']
  ]);
  unsubscribe();
});

test('appendOutputPublishesOnlyNewChunksAndReplacesWhenCapped', () => {
  const log = createOperationLog();
  const operationId = log.begin({ projectName: 'Hurricane', actionName: 'Build', actionType: 'Application' });
  const updates = [];
  log.subscribeOutput(update => updates.push(update));

  log.appendOutput(operationId, 'standardOutput', 'first line' + '\n');
  log.appendOutput(operationId, 'standardOutput', 'second line' + '\n');
  log.appendOutput(operationId, 'standardError', 'x'.repeat(33_000));

  assert.deepEqual(updates.map(update => [update.stream, update.text, update.replace === true]), [
    ['standardOutput', 'first line' + '\n', false],
    ['standardOutput', 'second line' + '\n', false],
    ['standardError', log.getEntries()[0].standardError, true]
  ]);
  assert.equal(updates[2].text.length, 32_768);
  assert.ok(updates[2].text.endsWith('[output truncated]'));
});

test('clearRetainsEntriesWithActiveOutputMonitors', () => {
  const log = createOperationLog();
  const operationId = log.begin({ projectName: 'Hurricane', actionName: 'Open editor', actionType: 'Application' });
  log.complete(operationId, { testMode: false, exitCode: null, processId: 42 });

  log.clear();

  assert.equal(log.getEntries().length, 1);
  assert.equal(log.getEntries()[0].outputActive, true);
});

test('completePreservesApplicationOutputReceivedBeforeStartResponse', () => {
  const log = createOperationLog();
  const operationId = log.begin({ projectName: 'Hurricane', actionName: 'Open editor', actionType: 'Application' });
  log.appendOutput(operationId, 'standardOutput', 'editor ready');

  log.complete(operationId, { testMode: false, exitCode: null, processId: 42 });

  assert.equal(log.getEntries()[0].standardOutput, 'editor ready');
  assert.equal(log.getEntries()[0].outputActive, true);
});

test('lateLaunchResponseDoesNotReactivateAnAlreadyFinishedOutputMonitor', () => {
  const log = createOperationLog();
  const operationId = log.begin({ projectName: 'Hurricane', actionName: 'Quick app', actionType: 'Application' });

  assert.equal(log.finishOutput(operationId), true);
  log.complete(operationId, { testMode: false, exitCode: null, processId: 42 });

  assert.equal(log.getEntries()[0].outputActive, false);
});

test('finishOutputMakesEntryClearable', () => {
  const log = createOperationLog();
  const operationId = log.begin({ projectName: 'Hurricane', actionName: 'Open editor', actionType: 'Application' });
  log.complete(operationId, { testMode: false, exitCode: null, processId: 42 });
  log.appendOutput(operationId, 'standardOutput', 'editor ready');

  assert.equal(log.finishOutput(operationId), true);
  assert.equal(log.getEntries()[0].outputActive, false);
  log.clear();
  assert.deepEqual(log.getEntries(), []);
});

test('outputActivityReflectsMonitorCompletionAfterLaunch', () => {
  const log = createOperationLog();
  const operationId = log.begin({ projectName: 'Hurricane', actionName: 'Open editor', actionType: 'Application' });
  log.complete(operationId, { testMode: false, exitCode: null, processId: 42 });

  assert.equal(log.isOutputActive(operationId), true);
  log.finishOutput(operationId);
  assert.equal(log.isOutputActive(operationId), false);
});

test('clear removes completed operations and publishes the empty history', () => {
  const log = createOperationLog();
  const operationId = log.begin({ projectName: 'Hurricane', actionName: 'Load playlist', actionType: 'TeaBoxPlaylist' });
  log.complete(operationId, { testMode: false, exitCode: 0 });
  const snapshots = [];
  log.subscribe(entries => snapshots.push(entries));

  log.clear();

  assert.deepEqual(log.getEntries(), []);
  assert.deepEqual(snapshots.at(-1), []);
});

test('clear preserves running operations so their results are still recorded', () => {
  const log = createOperationLog();
  const operationId = log.begin({ projectName: 'Hurricane', actionName: 'Build', actionType: 'Application' });

  log.clear();

  assert.equal(log.getEntries().length, 1);
  assert.equal(log.complete(operationId, { testMode: false, exitCode: 0 }), true);
  assert.equal(log.getEntries()[0].status, 'Completed');
});
