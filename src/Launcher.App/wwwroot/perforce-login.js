(() => {
  function createPerforceLoginController(bridge, setStatus, setLatestSyncStatus = null) {
    let selectedProjectId = null;
    let selectionGeneration = 0;
    let loginInProgressGeneration = null;
    let latestSyncRequest = null;

    function isCurrentSelection(projectId, generation) {
      return projectId === selectedProjectId && generation === selectionGeneration;
    }

    function refreshLatestSyncedChange(
      projectId = selectedProjectId,
      generation = selectionGeneration) {
      if (typeof setLatestSyncStatus !== 'function') return Promise.resolve();
      if (!projectId || !isCurrentSelection(projectId, generation)) {
        setLatestSyncStatus('Latest synced CL: None');
        return Promise.resolve();
      }
      if (loginInProgressGeneration === generation) return Promise.resolve();

      if (latestSyncRequest
          && latestSyncRequest.projectId === projectId
          && latestSyncRequest.generation === generation) {
        return latestSyncRequest.promise;
      }

      setLatestSyncStatus('Latest synced CL: None');
      let latestRequest;
      try {
        latestRequest = bridge.request('perforce-latest-synced-change', { projectId });
      } catch {
        return Promise.resolve();
      }

      const requestState = { projectId, generation, promise: null };
      requestState.promise = Promise.resolve(latestRequest).then(result => {
        if (!isCurrentSelection(projectId, generation)) return;
        const changeNumber = Number(result?.changeNumber);
        setLatestSyncStatus(Number.isSafeInteger(changeNumber) && changeNumber > 0
          ? `Latest synced CL: ${changeNumber}`
          : 'Latest synced CL: None');
      }).catch(() => {
        if (isCurrentSelection(projectId, generation))
          setLatestSyncStatus('Latest synced CL: None');
      }).finally(() => {
        if (latestSyncRequest === requestState)
          latestSyncRequest = null;
      });
      latestSyncRequest = requestState;
      return requestState.promise;
    }

    function login(projectId) {
      const generation = ++selectionGeneration;
      loginInProgressGeneration = generation;
      setStatus('Logging in to Perforce…', '');
      if (typeof setLatestSyncStatus === 'function')
        setLatestSyncStatus('Latest synced CL: None');
      let loginRequest;
      try {
        loginRequest = bridge.request('perforce-login', { projectId });
      } catch {
        if (isCurrentSelection(projectId, generation)) {
          loginInProgressGeneration = null;
          setStatus('Perforce login could not be completed.', 'error');
        }
        return refreshLatestSyncedChange(projectId, generation);
      }

      return Promise.resolve(loginRequest).then(async result => {
        if (!isCurrentSelection(projectId, generation)) return;
        loginInProgressGeneration = null;

        const succeeded = result?.succeeded === true;
        const statusMessage = typeof result?.statusMessage === 'string' && result.statusMessage.trim()
          ? result.statusMessage
          : succeeded
            ? 'Perforce login succeeded.'
            : 'Perforce login could not be completed.';
        setStatus(statusMessage, succeeded ? '' : 'error');
        await refreshLatestSyncedChange(projectId, generation);
      }).catch(async () => {
        if (isCurrentSelection(projectId, generation)) {
          loginInProgressGeneration = null;
          setStatus('Perforce login could not be completed.', 'error');
          await refreshLatestSyncedChange(projectId, generation);
        }
      });
    }

    function select(project) {
      const projectId = typeof project?.id === 'string' && project.id.trim()
        ? project.id
        : null;
      if (projectId === selectedProjectId) return Promise.resolve();

      selectedProjectId = projectId;
      selectionGeneration++;
      if (!projectId) {
        loginInProgressGeneration = null;
        setStatus('');
        if (typeof setLatestSyncStatus === 'function')
          setLatestSyncStatus('Latest synced CL: None');
        return Promise.resolve();
      }

      return login(projectId);
    }

    function retry(projectId = selectedProjectId) {
      if (!projectId || projectId !== selectedProjectId) return Promise.resolve();
      return login(projectId);
    }

    return { select, retry, refreshLatestSyncedChange };
  }

  if (typeof module === 'object' && module.exports) {
    module.exports = { createPerforceLoginController };
  } else if (typeof window !== 'undefined') {
    window.perforceLogin = { createPerforceLoginController };
  }
})();
