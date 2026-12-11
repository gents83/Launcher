(() => {
  const DEFAULT_MAX_ENTRIES = 100;
  const MAX_OUTPUT_CHARACTERS = 32_768;
  const OUTPUT_TRUNCATION_MARKER = '\n[output truncated]';

  function asText(value) {
    return typeof value === 'string' ? value : '';
  }

  function capOutput(value) {
    const output = asText(value);
    if (output.length <= MAX_OUTPUT_CHARACTERS) return output;

    return output.slice(0, MAX_OUTPUT_CHARACTERS - OUTPUT_TRUNCATION_MARKER.length)
      + OUTPUT_TRUNCATION_MARKER;
  }

  function createOperationLog(options = {}) {
    const maxEntries = Number.isInteger(options.maxEntries) && options.maxEntries > 0
      ? options.maxEntries
      : DEFAULT_MAX_ENTRIES;
    const now = typeof options.now === 'function' ? options.now : () => new Date();
    const entries = [];
    const listeners = new Set();
    const outputListeners = new Set();
    let nextId = 0;

    function snapshot() {
      return entries.map(entry => ({ ...entry }));
    }

    function publish() {
      const currentEntries = snapshot();
      listeners.forEach(listener => listener(currentEntries));
    }

    function publishOutput(update) {
      outputListeners.forEach(listener => listener(update));
    }

    function findPendingEntry(id) {
      const entry = entries.find(candidate => candidate.id === id);
      return entry && entry.completedAt === null ? entry : null;
    }

    return {
      begin({ projectName = '', actionName = '', actionType = '' } = {}) {
        const entry = {
          id: `operation-${++nextId}`,
          projectName: asText(projectName),
          actionName: asText(actionName),
          actionType: asText(actionType),
          status: 'Running',
          startedAt: now().toISOString(),
          completedAt: null,
          exitCode: null,
          standardOutput: '',
          standardError: '',
          outputActive: actionType === 'Application',
          error: ''
        };
        entries.push(entry);
        if (entries.length > maxEntries) entries.splice(0, entries.length - maxEntries);
        publish();
        return entry.id;
      },

      complete(id, result = {}) {
        const entry = findPendingEntry(id);
        if (!entry) return false;

        entry.completedAt = now().toISOString();
        entry.exitCode = Number.isInteger(result.exitCode) ? result.exitCode : null;
        if (result.testMode === true) {
          entry.status = 'Test mode';
        } else if (entry.actionType === 'Application' && result.operationCompleted === true) {
          entry.status = 'Completed';
        } else if (entry.actionType === 'Application' && entry.exitCode === null) {
          entry.status = 'Started';
        } else {
          entry.status = entry.exitCode === 0 ? 'Completed' : 'Failed';
        }
        if (result.testMode !== true
          && entry.actionType === 'TeaBoxPlaylist'
          && Number.isInteger(entry.exitCode)
          && entry.exitCode !== 0) {
          entry.error = `TeaBox playlist exited with code ${entry.exitCode}.`;
        }
        entry.standardOutput = capOutput(asText(result.standardOutput) || entry.standardOutput);
        entry.standardError = capOutput(asText(result.standardError) || entry.standardError);
        const hasApplicationOutputMonitor = result.testMode !== true
          && entry.actionType === 'Application'
          && Number.isInteger(result.processId);
        entry.outputActive = hasApplicationOutputMonitor
          && entry.outputActive
          && result.operationCompleted !== true;
        publish();
        return true;
      },

      fail(id, message) {
        const entry = findPendingEntry(id);
        if (!entry) return false;

        entry.status = 'Failed';
        entry.outputActive = false;
        entry.error = asText(message).slice(0, 2_048);
        entry.completedAt = now().toISOString();
        publish();
        return true;
      },

      appendOutput(id, stream, text) {
        const entry = entries.find(candidate => candidate.id === id);
        if (!entry || (entry.completedAt !== null && !entry.outputActive)) return false;

        const propertyName = stream === 'standardOutput'
          ? 'standardOutput'
          : stream === 'standardError'
            ? 'standardError'
            : null;
        if (!propertyName) return false;

        const chunk = asText(text);
        const combinedOutput = entry[propertyName] + chunk;
        const nextOutput = capOutput(combinedOutput);
        if (nextOutput === entry[propertyName]) return false;

        const replace = nextOutput.length < combinedOutput.length;
        entry[propertyName] = nextOutput;
        publishOutput({ operationId: id, stream, text: replace ? nextOutput : chunk, replace });
        return true;
      },

      finishOutput(id) {
        const entry = entries.find(candidate => candidate.id === id);
        if (!entry || !entry.outputActive) return false;

        entry.outputActive = false;
        publishOutput({ operationId: id, stream: null, text: '', isComplete: true });
        return true;
      },

      isOutputActive(id) {
        const entry = entries.find(candidate => candidate.id === id);
        return entry?.status === 'Running' || entry?.outputActive === true;
      },

      canClear() {
        return entries.some(entry => entry.completedAt !== null && entry.outputActive !== true);
      },

      clear() {
        const retainedEntries = entries.filter(entry => entry.completedAt === null || entry.outputActive);
        entries.splice(0, entries.length, ...retainedEntries);
        publish();
      },

      getEntries: snapshot,

      subscribe(listener) {
        if (typeof listener !== 'function') {
          throw new TypeError('An operation-log listener is required.');
        }
        listeners.add(listener);
        listener(snapshot());
        return () => listeners.delete(listener);
      },

      subscribeOutput(listener) {
        if (typeof listener !== 'function') {
          throw new TypeError('An operation-output listener is required.');
        }
        outputListeners.add(listener);
        return () => outputListeners.delete(listener);
      }
    };
  }

  if (typeof module === 'object' && module.exports) {
    module.exports = { createOperationLog };
  } else {
    window.operationLog = { createOperationLog };
  }
})();
