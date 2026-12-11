const assert = require('node:assert/strict');
const test = require('node:test');

let createOperationNotifications;
let resolveOperationNotice;
try {
  ({ createOperationNotifications, resolveOperationNotice } = require('../../../src/Launcher.App/wwwroot/operation-notifications.js'));
} catch (error) {
  if (error.code !== 'MODULE_NOT_FOUND' || !error.message.includes('operation-notifications.js')) throw error;
}

function createNotifications(options) {
  assert.equal(typeof createOperationNotifications, 'function',
    'operation-notifications.js must export createOperationNotifications');
  return createOperationNotifications(options);
}

function createScheduler() {
  const scheduled = [];
  return {
    scheduled,
    schedule(callback, delay) {
      scheduled.push({ callback, delay });
    }
  };
}

test('TestMode results use SUCCESS and retain the TEST MODE action label', () => {
  assert.equal(typeof resolveOperationNotice, 'function',
    'operation-notifications.js must export resolveOperationNotice');
  if (typeof resolveOperationNotice !== 'function') return;

  assert.deepEqual(
    resolveOperationNotice({ testMode: true }, { actionType: 'TeaBox playlist', name: 'Build' }),
    { status: 'SUCCESS', actionName: 'TEST MODE — Build', operationCompleted: false });
});

test('P4V workflow completion is reported separately from the launched process lifetime', () => {
  assert.equal(typeof resolveOperationNotice, 'function',
    'operation-notifications.js must export resolveOperationNotice');
  if (typeof resolveOperationNotice !== 'function') return;

  assert.deepEqual(
    resolveOperationNotice(
      { exitCode: null },
      { id: 'button:open-perforce', actionType: 'Application', name: 'Open P4V' }),
    { status: 'SUCCESS', actionName: 'Open P4V', operationCompleted: true });
});

test('normal operation notices preserve application and playlist success/failure rules', () => {
  assert.equal(typeof resolveOperationNotice, 'function',
    'operation-notifications.js must export resolveOperationNotice');
  if (typeof resolveOperationNotice !== 'function') return;

  assert.deepEqual(
    resolveOperationNotice({ exitCode: 8 }, { actionType: 'Application', name: 'Editor' }),
    { status: 'SUCCESS', actionName: 'Editor', operationCompleted: false });
  assert.deepEqual(
    resolveOperationNotice({ exitCode: 0 }, { actionType: 'TeaBox playlist', name: 'Build' }),
    { status: 'SUCCESS', actionName: 'Build', operationCompleted: false });
  assert.deepEqual(
    resolveOperationNotice({ exitCode: 2 }, { actionType: 'TeaBox playlist', name: 'Build' }),
    { status: 'FAILURE', actionName: 'Build', operationCompleted: false });
});

test('notifications keep operation IDs unique and associate each result with its action', () => {
  const { scheduled, schedule } = createScheduler();
  const notifications = createNotifications({ schedule });

  notifications.show('operation-1', 'SUCCESS', 'Open editor');
  notifications.show('operation-2', 'FAILURE', 'Load playlist');

  assert.deepEqual(notifications.getNotifications(), [
    { operationId: 'operation-1', status: 'SUCCESS', actionName: 'Open editor' },
    { operationId: 'operation-2', status: 'FAILURE', actionName: 'Load playlist' }
  ]);
  assert.equal(new Set(notifications.getNotifications().map(item => item.operationId)).size, 2);
  assert.equal(scheduled.length, 2);
});

test('each notification has an immutable published snapshot', () => {
  const { schedule } = createScheduler();
  const notifications = createNotifications({ schedule });
  const snapshots = [];
  notifications.subscribe(snapshot => snapshots.push(snapshot));

  notifications.show('operation-1', 'SUCCESS', 'Open editor');

  assert.equal(snapshots.length, 2);
  assert.ok(Object.isFrozen(snapshots[0]));
  assert.ok(Object.isFrozen(snapshots[1]));
  assert.ok(Object.isFrozen(snapshots[1][0]));
  assert.throws(() => snapshots[1].push({}), TypeError);
  assert.equal(Reflect.set(snapshots[1][0], 'status', 'FAILURE'), false);
  assert.equal(notifications.getNotifications()[0].status, 'SUCCESS');
});

test('each operation schedules an independent dismissal after exactly three seconds', () => {
  const { scheduled, schedule } = createScheduler();
  const notifications = createNotifications({ schedule });

  notifications.show('operation-1', 'SUCCESS', 'Open editor');
  notifications.show('operation-2', 'FAILURE', 'Load playlist');

  assert.deepEqual(scheduled.map(item => item.delay), [3_000, 3_000]);

  scheduled[1].callback();
  assert.deepEqual(notifications.getNotifications(), [
    { operationId: 'operation-1', status: 'SUCCESS', actionName: 'Open editor' }
  ]);

  scheduled[0].callback();
  assert.deepEqual(notifications.getNotifications(), []);
});

test('expired notices are removed when a delayed timer is skipped while the launcher is unfocused', () => {
  const { scheduled, schedule } = createScheduler();
  let now = 10_000;
  const notifications = createNotifications({ schedule, now: () => now });

  notifications.show('operation-1', 'SUCCESS', 'Open P4V');
  now += 3_000;

  assert.equal(notifications.dismissExpired(), 1);
  assert.deepEqual(notifications.getNotifications(), []);
  scheduled[0].callback();
  assert.deepEqual(notifications.getNotifications(), []);
});

test('dismiss removes only the notification with the matching operation ID', () => {
  const { schedule } = createScheduler();
  const notifications = createNotifications({ schedule });

  notifications.show('operation-1', 'SUCCESS', 'Open editor');
  notifications.show('operation-2', 'FAILURE', 'Load playlist');
  notifications.dismiss('operation-1');

  assert.deepEqual(notifications.getNotifications(), [
    { operationId: 'operation-2', status: 'FAILURE', actionName: 'Load playlist' }
  ]);
});

test('a stale timer cannot dismiss a replacement notice for the same operation ID', () => {
  const { scheduled, schedule } = createScheduler();
  const notifications = createNotifications({ schedule });

  notifications.show('operation-1', 'SUCCESS', 'Open editor');
  notifications.show('operation-1', 'FAILURE', 'Open editor');
  scheduled[0].callback();

  assert.deepEqual(notifications.getNotifications(), [
    { operationId: 'operation-1', status: 'FAILURE', actionName: 'Open editor' }
  ]);

  scheduled[1].callback();
  assert.deepEqual(notifications.getNotifications(), []);
});

test('publication continues after a listener throws and still schedules dismissal', () => {
  const { scheduled, schedule } = createScheduler();
  const notifications = createNotifications({ schedule });
  const receivedSnapshots = [];
  notifications.subscribe(snapshot => {
    if (snapshot.length > 0) throw new Error('update listener failed');
  });
  notifications.subscribe(snapshot => receivedSnapshots.push(snapshot));

  notifications.show('operation-1', 'SUCCESS', 'Open editor');

  assert.deepEqual(receivedSnapshots.map(snapshot => snapshot.length), [0, 1]);
  assert.deepEqual(scheduled.map(timer => timer.delay), [3_000]);
});

test('a listener that throws during its initial subscription is removed before the error propagates', () => {
  const { schedule } = createScheduler();
  const notifications = createNotifications({ schedule });
  const expectedError = new Error('initial listener failed');
  let calls = 0;

  assert.throws(() => notifications.subscribe(() => {
    calls++;
    if (calls === 1) throw expectedError;
  }), error => error === expectedError);

  notifications.show('operation-1', 'SUCCESS', 'Open editor');

  assert.equal(calls, 1);
});

test('a failed duplicate subscription keeps the original listener registered', () => {
  const { schedule } = createScheduler();
  const notifications = createNotifications({ schedule });
  const expectedError = new Error('duplicate initial callback failed');
  let calls = 0;
  const listener = () => {
    calls++;
    if (calls === 2) throw expectedError;
  };

  notifications.subscribe(listener);
  assert.throws(() => notifications.subscribe(listener), error => error === expectedError);

  notifications.show('operation-1', 'SUCCESS', 'Open editor');

  assert.equal(calls, 3);
});
