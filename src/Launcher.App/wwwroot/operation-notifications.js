(() => {
  const NOTIFICATION_LIFETIME_MS = 3_000;

  function resolveOperationNotice(result, action) {
    const testMode = result.testMode === true;
    const succeeded = testMode
      || action.actionType === 'Application'
      || result.exitCode === 0;

    return {
      status: succeeded ? 'SUCCESS' : 'FAILURE',
      actionName: testMode ? `TEST MODE — ${action.name}` : action.name,
      operationCompleted: action.id === 'button:open-perforce'
    };
  }

  function createOperationNotifications(options = {}) {
    const schedule = typeof options.schedule === 'function'
      ? options.schedule
      : (callback, delay) => setTimeout(callback, delay);
    const now = typeof options.now === 'function' ? options.now : () => Date.now();
    const notifications = [];
    const expirationTimes = new WeakMap();
    const listeners = new Set();

    function snapshot() {
      return Object.freeze(notifications.map(notification => Object.freeze({ ...notification })));
    }

    function publish() {
      const currentNotifications = snapshot();
      listeners.forEach(listener => {
        try {
          listener(currentNotifications);
        } catch {
          // One subscriber must not block other updates or operation cleanup.
        }
      });
    }

    function dismiss(operationId) {
      const index = notifications.findIndex(notification => notification.operationId === operationId);
      if (index < 0) return;

      notifications.splice(index, 1);
      publish();
    }

    function dismissExpired() {
      const currentTime = now();
      const expired = notifications.filter(notification =>
        currentTime >= expirationTimes.get(notification));
      expired.forEach(notification => dismiss(notification.operationId));
      return expired.length;
    }

    return {
      show(operationId, status, actionName) {
        const notification = Object.freeze({ operationId, status, actionName });
        const existingIndex = notifications.findIndex(item => item.operationId === operationId);
        expirationTimes.set(notification, now() + NOTIFICATION_LIFETIME_MS);

        if (existingIndex < 0) {
          notifications.push(notification);
        } else {
          notifications[existingIndex] = notification;
        }
        publish();

        schedule(() => {
          if (notifications.includes(notification)) dismiss(operationId);
        }, NOTIFICATION_LIFETIME_MS);
      },

      dismiss,
      dismissExpired,

      getNotifications: snapshot,

      subscribe(listener) {
        if (typeof listener !== 'function') {
          throw new TypeError('An operation-notification listener is required.');
        }
        const wasSubscribed = listeners.has(listener);
        listeners.add(listener);
        try {
          listener(snapshot());
        } catch (error) {
          if (!wasSubscribed) listeners.delete(listener);
          throw error;
        }
        return () => listeners.delete(listener);
      }
    };
  }

  if (typeof module === 'object' && module.exports) {
    module.exports = { createOperationNotifications, resolveOperationNotice };
  } else {
    window.operationNotifications = { createOperationNotifications, resolveOperationNotice };
  }
})();
