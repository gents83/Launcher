const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const {
  buildSettingsSavePayload,
  canDismissSettingsDialog,
  engineFolderForRole,
  roleForEngineFolder,
  snapshotValueForField
} = require('../../../src/Launcher.App/wwwroot/teabox-settings.js');

class FakeElement {
  constructor() {
    this.children = [];
    this.dataset = {};
    this.listeners = new Map();
  }

  addEventListener(type, listener) {
    this.listeners.set(type, listener);
  }

  dispatch(type, event = {}) {
    return this.listeners.get(type)?.(event);
  }

  append(...elements) {
    this.children.push(...elements);
  }

  appendChild(element) {
    this.children.push(element);
  }

  replaceChildren(...elements) {
    this.children = elements;
  }

  querySelector(selector) {
    if (selector === 'option[value="custom"]') return this.customOption;
    if (selector === 'input[name="settings-password-action"]:checked') {
      return this.findCheckedInput(this);
    }
    return null;
  }

  findCheckedInput(element) {
    for (const child of element.children) {
      if (child.type === 'radio' && child.name === 'settings-password-action' && child.checked) return child;
      const checkedInput = this.findCheckedInput(child);
      if (checkedInput) return checkedInput;
    }
    return null;
  }

  setAttribute() {}
  focus() {}
  reset() {}

  showModal() {
    this.open = true;
  }

  close(returnValue) {
    this.open = false;
    this.returnValue = returnValue;
    this.dispatch('close');
  }
}

function createSettingsDialogFixture() {
  const ids = [
    'teabox-settings-form', 'teabox-settings-fields', 'settings-project-name',
    'settings-engine-role', 'settings-engine-folder', 'settings-engine-folder-field',
    'settings-password-state', 'settings-password-options', 'settings-new-password',
    'settings-password-input-field', 'settings-status', 'settings-save', 'settings-cancel',
    'settings-perforce-server', 'settings-perforce-user-name', 'settings-perforce-workspace',
    'settings-perforce-view', 'settings-workspace-root', 'settings-project-folder-name',
    'settings-perforce-server-conflict', 'settings-perforce-user-name-conflict',
    'settings-perforce-workspace-conflict', 'settings-workspace-root-conflict', 'settings-workspace-setup',
    'settings-perforce-details', 'settings-perforce-summary', 'settings-password-details', 'settings-password-summary'
  ];
  const elements = Object.fromEntries(ids.map(id => [id, new FakeElement()]));
  elements['settings-perforce-details'].open = false;
  elements['settings-password-details'].open = false;
  elements['settings-engine-role'].customOption = new FakeElement();
  return { elements, dialog: new FakeElement() };
}

const editableFields = {
  perforceServer: 'p4.example:1666',
  perforceUserName: 'fixture-user',
  perforceWorkspace: 'fixture-client',
  workspaceView: '//depot/main/... //{Workspace}/...',
  workspaceRoot: 'D:\\workspace',
  projectFolderName: 'SampleProject',
  engineFolder: 'Engine',
  resolutions: [],
  settingsFilePath: 'D:\\must-not-cross-the-bridge',
  path: 'D:\\also-not-allowed',
  newPassword: 'untrusted-field-value'
};

test('keeps Perforce Setup visible and collapses connection details by default', () => {
  const html = fs.readFileSync(
    path.join(__dirname, '../../../src/Launcher.App/wwwroot/index.html'),
    'utf8'
  );
  const connectionHeading = html.indexOf('<h3 id="settings-perforce-heading">Perforce connection</h3>');
  const setupButton = html.indexOf('<button id="settings-workspace-setup"');
  const detailsTag = html.match(/<details id="settings-perforce-details"[^>]*>/)?.[0];
  const detailsIndex = html.indexOf('id="settings-perforce-details"');
  const serverField = html.indexOf('id="settings-perforce-server"');
  const passwordDetailsTag = html.match(/<details id="settings-password-details"[^>]*>/)?.[0];

  assert.ok(connectionHeading >= 0 && connectionHeading < setupButton && setupButton < detailsIndex);
  assert.ok(detailsIndex < serverField);
  assert.ok(detailsTag);
  assert.doesNotMatch(detailsTag, /\bopen\b/);
  assert.ok(passwordDetailsTag);
  assert.doesNotMatch(passwordDetailsTag, /\bopen\b/);
  assert.match(html, /id="settings-workspace-setup"[\s\S]*?>\s*Perforce Setup\s*</);
  assert.match(html, /id="settings-workspace-setup"[^>]*aria-label="Open Perforce Setup"/);
  assert.match(html, /<h3 id="settings-project-heading">Project settings<\/h3>/);
  assert.doesNotMatch(html, /<h3 id="settings-unreal-heading">UnrealPlugin<\/h3>/);
  for (const id of [
    'settings-perforce-server',
    'settings-perforce-user-name',
    'settings-perforce-workspace',
    'settings-workspace-root',
    'settings-perforce-view'
  ]) {
    const output = html.match(new RegExp(`<output[^>]*id="${id}"[^>]*>`))?.[0];
    assert.ok(output, `${id} is a display-only output`);
    assert.match(output, /aria-readonly="true"/);
    assert.doesNotMatch(output, /tabindex|onclick/i);
    assert.doesNotMatch(html, new RegExp(`<input[^>]*id="${id}"`));
  }
});

test('requires Perforce Setup rather than manual conflict choices for Perforce-owned values', async () => {
  const previousDocument = global.document;
  const { elements, dialog } = createSettingsDialogFixture();
  const snapshot = {
    projectName: 'Project A',
    perforceServer: { value: 'p4.current:1666', branchValue: 'p4.branch:1666', projectOptionsValue: 'p4.options:1666' },
    perforceUserName: { value: 'fixture-user', branchValue: 'branch-user', projectOptionsValue: 'options-user' },
    perforceWorkspace: { value: 'fixture-client', branchValue: 'branch-client', projectOptionsValue: 'options-client' },
    workspaceRoot: { value: 'D:\\workspace', branchValue: 'D:\\branch', projectOptionsValue: 'D:\\options' },
    projectFolderName: 'ProjectA',
    engineFolder: 'Engine',
    engineFolderRole: 'non-programmer',
    passwordState: 'saved'
  };
  const bridge = { request: async () => snapshot };
  global.document = {
    getElementById: id => elements[id],
    createElement: () => new FakeElement()
  };

  try {
    const settingsDialog = require('../../../src/Launcher.App/wwwroot/teabox-settings.js').attachSettingsDialog({
      button: new FakeElement(),
      dialog,
      getSelectedProject: () => ({ id: 'project-a', name: 'Project A', canConfigureTeaBox: true }),
      bridge
    });

    await settingsDialog.loadSelectedProject();

    const conflict = elements['settings-perforce-server-conflict'];
    assert.equal(conflict.hidden, false);
    assert.equal(conflict.children.length, 1);
    assert.match(conflict.children[0].textContent, /Perforce Setup/);
    assert.equal(elements['settings-perforce-details'].open, true);
    assert.match(elements['settings-perforce-summary'].textContent, /needs attention/i);
    assert.equal(elements['settings-password-details'].open, false);
    assert.equal(elements['settings-save'].disabled, true);
  } finally {
    if (previousDocument === undefined) delete global.document;
    else global.document = previousDocument;
  }
});

test('keeps saved password management collapsed and opens it when credentials need resolution', async () => {
  const previousDocument = global.document;
  const { elements, dialog } = createSettingsDialogFixture();
  const snapshot = {
    projectName: 'Project A',
    perforceServer: { value: 'p4.example:1666', branchValue: null, projectOptionsValue: null },
    perforceUserName: { value: 'fixture-user', branchValue: null, projectOptionsValue: null },
    perforceWorkspace: { value: 'fixture-client', branchValue: null, projectOptionsValue: null },
    workspaceRoot: { value: 'D:\\workspace', branchValue: null, projectOptionsValue: null },
    projectFolderName: 'ProjectA',
    engineFolder: 'Engine',
    engineFolderRole: 'non-programmer',
    passwordState: 'saved'
  };
  const bridge = { request: async () => snapshot };
  global.document = {
    getElementById: id => elements[id],
    createElement: () => new FakeElement()
  };

  try {
    const settingsDialog = require('../../../src/Launcher.App/wwwroot/teabox-settings.js').attachSettingsDialog({
      button: new FakeElement(),
      dialog,
      getSelectedProject: () => ({ id: 'project-a', name: 'Project A', canConfigureTeaBox: true }),
      bridge
    });

    await settingsDialog.loadSelectedProject();
    assert.equal(elements['settings-password-details'].open, false);
    assert.match(elements['settings-password-summary'].textContent, /password.*saved/i);

    snapshot.passwordState = 'conflict';
    await settingsDialog.loadSelectedProject();
    assert.equal(elements['settings-password-details'].open, true);
    assert.match(elements['settings-password-summary'].textContent, /needs attention/i);

    snapshot.passwordState = 'unreadable';
    await settingsDialog.loadSelectedProject();
    assert.equal(elements['settings-password-details'].open, true);
    assert.equal(elements['settings-password-input-field'].hidden, false);
  } finally {
    if (previousDocument === undefined) delete global.document;
    else global.document = previousDocument;
  }
});

test('recognizes the two engine folder defaults across slash and case differences', () => {
  assert.equal(roleForEngineFolder('src\\Engine'), 'programmer');
  assert.equal(roleForEngineFolder('SRC/engine/'), 'programmer');
  assert.equal(roleForEngineFolder('Engine'), 'non-programmer');
  assert.equal(roleForEngineFolder('engine/'), 'non-programmer');
});

test('classifies an unrecognized engine folder as custom', () => {
  assert.equal(roleForEngineFolder('C:\\custom\\Engine'), 'custom');
});

test('reads a lower-camel snapshot field using its descriptor source', () => {
  const snapshot = {
    perforceServer: {
      value: 'p4.fixture:1666',
      branchValue: null,
      projectOptionsValue: null
    }
  };
  const field = { name: 'PerforceServer', source: 'perforceServer' };

  assert.deepEqual(snapshotValueForField(snapshot, field), {
    value: 'p4.fixture:1666',
    branchValue: null,
    projectOptionsValue: null
  });
});

test('maps named engine roles to their exact TeaBox folder values', () => {
  assert.equal(engineFolderForRole('programmer'), 'src\\Engine');
  assert.equal(engineFolderForRole('non-programmer'), 'Engine');
});

test('keeps the current password out and allowlists settings sent to the bridge', () => {
  const payload = buildSettingsSavePayload('fixture-project', editableFields, { kind: 'keep' });

  assert.deepEqual(payload, {
    projectId: 'fixture-project',
    settings: {
      perforceServer: 'p4.example:1666',
      perforceUserName: 'fixture-user',
      perforceWorkspace: 'fixture-client',
      workspaceView: '//depot/main/... //{Workspace}/...',
      workspaceRoot: 'D:\\workspace',
      projectFolderName: 'SampleProject',
      engineFolder: 'Engine',
      resolutions: [],
      passwordResolution: 'keepCurrent'
    }
  });
  assert.equal('newPassword' in payload.settings, false);
  assert.equal('path' in payload, false);
  assert.equal('settingsFilePath' in payload.settings, false);
});

test('includes a password only for an explicit replacement action', () => {
  const payload = buildSettingsSavePayload('fixture-project', editableFields, {
    kind: 'replace',
    newPassword: 'replacement-only-fixture'
  });

  assert.equal(payload.settings.passwordResolution, 'replace');
  assert.equal(payload.settings.newPassword, 'replacement-only-fixture');
  assert.equal('settingsFilePath' in payload.settings, false);
  assert.equal('path' in payload.settings, false);
});

test('projects nested conflict resolutions to only field and source', () => {
  const payload = buildSettingsSavePayload('fixture-project', {
    ...editableFields,
    resolutions: [{
      field: 'PerforceServer',
      source: 'branch',
      settingsFilePath: 'D:\\must-not-cross-the-bridge'
    }]
  }, { kind: 'keep' });

  assert.deepEqual(payload.settings.resolutions, [{
    field: 'PerforceServer',
    source: 'branch'
  }]);
  assert.equal('settingsFilePath' in payload.settings.resolutions[0], false);
});

test('blocks dialog dismissal only while a save is in flight', () => {
  assert.equal(canDismissSettingsDialog(true), false);
  assert.equal(canDismissSettingsDialog(false), true);
});

test('closes the dialog before notifying that settings were saved', async () => {
  const previousDocument = global.document;
  const { elements, dialog } = createSettingsDialogFixture();
  const snapshot = {
    projectName: 'Project A',
    perforceServer: { value: 'p4.example:1666', branchValue: null, projectOptionsValue: null },
    perforceUserName: { value: 'fixture-user', branchValue: null, projectOptionsValue: null },
    perforceWorkspace: { value: 'fixture-client', branchValue: null, projectOptionsValue: null },
    workspaceRoot: { value: 'D:\\workspace', branchValue: null, projectOptionsValue: null },
    projectFolderName: 'ProjectA',
    engineFolder: 'Engine',
    engineFolderRole: 'non-programmer',
    passwordState: 'saved'
  };
  const requests = [];
  const bridge = {
    request(type, payload) {
      requests.push({ type, payload });
      return Promise.resolve(type === 'perforce-login'
        ? { succeeded: true, statusMessage: 'Perforce login succeeded.' }
        : snapshot);
    }
  };
  const login = require('../../../src/Launcher.App/wwwroot/perforce-login.js')
    .createPerforceLoginController(bridge, () => {});
  const saveNotifications = [];
  global.document = {
    getElementById: id => elements[id],
    createElement: () => new FakeElement()
  };

  try {
    await login.select({ id: 'project-a' });
    const settingsDialog = require('../../../src/Launcher.App/wwwroot/teabox-settings.js').attachSettingsDialog({
      button: new FakeElement(),
      dialog,
      getSelectedProject: () => ({ id: 'project-a', name: 'Project A', canConfigureTeaBox: true }),
      bridge,
      onSaved: projectId => {
        saveNotifications.push({ projectId, dialogOpen: dialog.open });
        login.retry(projectId);
      }
    });

    await settingsDialog.loadSelectedProject();
    await elements['teabox-settings-form'].dispatch('submit', { preventDefault() {} });

    assert.equal(dialog.open, false);
    assert.deepEqual(saveNotifications, [{ projectId: 'project-a', dialogOpen: false }]);
    assert.deepEqual(requests.map(request => request.type), [
      'perforce-login',
      'teabox-settings-load',
      'teabox-settings-save',
      'perforce-login'
    ]);
    assert.deepEqual(requests.at(-1).payload, { projectId: 'project-a' });
  } finally {
    if (previousDocument === undefined) delete global.document;
    else global.document = previousDocument;
  }
});

test('keeps settings open and restores saved values when initial workspace sync needs retry', async () => {
  const previousDocument = global.document;
  const { elements, dialog } = createSettingsDialogFixture();
  const snapshot = {
    projectName: 'Project A',
    perforceServer: { value: 'p4.example:1666', branchValue: null, projectOptionsValue: null },
    perforceUserName: { value: 'fixture-user', branchValue: null, projectOptionsValue: null },
    perforceWorkspace: { value: 'fixture-client', branchValue: null, projectOptionsValue: null },
    workspaceRoot: { value: 'D:\\workspace', branchValue: null, projectOptionsValue: null },
    projectFolderName: 'ProjectA',
    engineFolder: 'Engine',
    engineFolderRole: 'non-programmer',
    passwordState: 'saved'
  };
  const savedSnapshot = { ...snapshot, projectFolderName: 'SavedProject' };
  const bridge = {
    request: async type => type === 'teabox-settings-load'
      ? snapshot
      : {
        settings: savedSnapshot,
        workspaceProvisioningRequired: true,
        workspaceProvisioned: false,
        statusMessage: 'Settings were saved. Save again to retry.'
      }
  };
  global.document = {
    getElementById: id => elements[id],
    createElement: () => new FakeElement()
  };

  try {
    let savedNotifications = 0;
    const settingsDialog = require('../../../src/Launcher.App/wwwroot/teabox-settings.js').attachSettingsDialog({
      button: new FakeElement(),
      dialog,
      getSelectedProject: () => ({ id: 'project-a', name: 'Project A', canConfigureTeaBox: true }),
      bridge,
      onSaved: () => savedNotifications++
    });

    await settingsDialog.loadSelectedProject();
    await elements['teabox-settings-form'].dispatch('submit', { preventDefault() {} });

    assert.equal(dialog.open, true);
    assert.equal(savedNotifications, 0);
    assert.equal(elements['settings-project-folder-name'].value, 'SavedProject');
    assert.equal(elements['settings-status'].textContent, 'Settings were saved. Save again to retry.');
    assert.equal(elements['settings-status'].dataset.kind, 'error');
    assert.equal(elements['settings-save'].disabled, false);
  } finally {
    if (previousDocument === undefined) delete global.document;
    else global.document = previousDocument;
  }
});

test('opens the dedicated workspace window and reloads settings after it closes', async () => {
  const previousDocument = global.document;
  const { elements, dialog } = createSettingsDialogFixture();
  const snapshot = {
    projectName: 'Project A',
    perforceServer: { value: 'p4.example:1666', branchValue: null, projectOptionsValue: null },
    perforceUserName: { value: 'fixture-user', branchValue: null, projectOptionsValue: null },
    perforceWorkspace: { value: 'fixture-client', branchValue: null, projectOptionsValue: null },
    workspaceRoot: { value: 'D:\\workspace', branchValue: null, projectOptionsValue: null },
    projectFolderName: 'ProjectA',
    engineFolder: 'Engine',
    engineFolderRole: 'non-programmer',
    passwordState: 'saved'
  };
  const requests = [];
  const bridge = {
    async request(type, payload) {
      requests.push({ type, payload });
      if (type === 'teabox-workspace-setup-open') {
        return { projectId: 'project-a', showWorkspaceSetupWindow: true };
      }
      return snapshot;
    }
  };
  global.document = {
    getElementById: id => elements[id],
    createElement: () => new FakeElement()
  };

  try {
    const settingsDialog = require('../../../src/Launcher.App/wwwroot/teabox-settings.js').attachSettingsDialog({
      button: new FakeElement(),
      dialog,
      getSelectedProject: () => ({ id: 'project-a', name: 'Project A', canConfigureTeaBox: true }),
      bridge
    });

    await settingsDialog.loadSelectedProject();
    await elements['settings-workspace-setup'].dispatch('click');

    assert.deepEqual(requests.map(request => request.type), [
      'teabox-settings-load',
      'teabox-workspace-setup-open',
      'teabox-settings-load'
    ]);
    assert.deepEqual(requests[1].payload, { projectId: 'project-a' });
    assert.equal(elements['settings-perforce-workspace'].value, 'fixture-client');
  } finally {
    if (previousDocument === undefined) delete global.document;
    else global.document = previousDocument;
  }
});
