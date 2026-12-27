/**
 * JARVIS Browser Bridge - Background Service Worker
 * Manages WebSocket connection to JARVIS and routes commands to content scripts.
 */

let wsConnection = null;
let connectionState = 'disconnected'; // 'disconnected', 'connecting', 'connected'
let sessionId = '';
let keepAliveTimer = null;
const operations = new Map();

class OperationTimeout extends Error {}

function abortOperations(socket) {
  for (const operation of operations.values()) {
    if (operation.socket === socket) operation.controller.abort();
  }
}

// Configuration
const JARVIS_HOST = 'localhost';
const JARVIS_PORT = 8765;
const KEEP_ALIVE_MS = 20_000;

/**
 * Connect to JARVIS WebSocket server
 */
async function connectToJarvis(token) {
  if (connectionState === 'connecting' || connectionState === 'connected') {
    console.log('[JARVIS] Already connected or connecting');
    return;
  }

  connectionState = 'connecting';
  sessionId = generateSessionId();

  try {
    if (!/^[A-Za-z0-9_-]{43}$/.test(token)) throw new Error('Invalid pairing token format');
    const wsUrl = `ws://${JARVIS_HOST}:${JARVIS_PORT}/`;
    const socket = new WebSocket(wsUrl, ['jarvis-bridge-v1', `jarvis-token.${token}`]);
    wsConnection = socket;

    socket.onopen = async () => {
      if (socket.protocol !== 'jarvis-bridge-v1') {
        if (socket === wsConnection) disconnect('error');
        return;
      }
      console.log('[JARVIS] WebSocket connected');
      
      // Send connection info
      const info = await getConnectionInfo();
      if (socket === wsConnection && socket.readyState === WebSocket.OPEN) {
        socket.send(JSON.stringify(info));
      }
      
    };

    socket.onmessage = (event) => {
      if (socket === wsConnection) handleMessage(socket, event.data);
    };

    socket.onerror = () => {
      if (socket !== wsConnection) return;
      console.error('[JARVIS] WebSocket connection failed');
      disconnect('error');
    };

    socket.onclose = () => {
      if (socket !== wsConnection) return;
      abortOperations(socket);
      console.log('[JARVIS] WebSocket closed');
      stopKeepAlive();
      connectionState = 'disconnected';
      wsConnection = null;
      updateBadge('disconnected');
    };

  } catch (error) {
    console.error('[JARVIS] Connection failed');
    connectionState = 'disconnected';
    updateBadge('error');
  }
}

/**
 * Disconnect from JARVIS
 */
function disconnect(state = 'disconnected') {
  const socket = wsConnection;
  wsConnection = null;
  abortOperations(socket);
  stopKeepAlive();
  connectionState = state;
  updateBadge(state);
  socket?.close();
}

function stopKeepAlive() {
  if (keepAliveTimer === null) return;
  clearInterval(keepAliveTimer);
  keepAliveTimer = null;
}

/**
 * Handle incoming message from JARVIS
 */
async function handleMessage(socket, data) {
  try {
    const message = JSON.parse(data);
    
    // Acknowledgment message
    if (message.type === 'ack') {
      if (connectionState !== 'connecting') return;
      connectionState = 'connected';
      keepAliveTimer = setInterval(() => {
        if (socket === wsConnection && socket.readyState === WebSocket.OPEN) {
          socket.send('keepalive');
        }
      }, KEEP_ALIVE_MS);
      updateBadge('connected');
      console.log('[JARVIS] Connection acknowledged:', message.message);
      return;
    }

    if (connectionState !== 'connected') return;
    if (message.type === 'cancel') {
      const operation = operations.get(message.id);
      if (operation?.socket === socket && operation.nonce === message.nonce)
        operation.controller.abort();
    } else if (message.method && typeof message.id === 'string' && !operations.has(message.id)) {
      const controller = new AbortController();
      operations.set(message.id, { socket, nonce: message.nonce, controller });
      try {
        await executeCommand(socket, message, controller.signal);
      } finally {
        operations.delete(message.id);
      }
    }

  } catch (error) {
    console.error('[JARVIS] Failed to handle message:', error);
  }
}

/**
 * Execute a command from JARVIS
 */
async function executeCommand(socket, command, signal) {
  const startTime = Date.now();
  let response = {
    id: command.id,
    nonce: command.nonce,
    success: false,
    error: null,
    errorCode: null,
    result: null,
    executionTimeMs: 0
  };

  try {
    validateCommand(command);
    signal?.throwIfAborted();
    // Get active tab
    const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
    
    if (!tab) {
      throw new Error('No active tab found');
    }

    signal?.throwIfAborted();
    // Execute command based on method
    switch (command.method) {
      case 'navigate':
        response.result = await executeNavigate(tab.id, command, signal);
        break;
      
      case 'click':
        response.result = await executeClick(tab.id, command);
        break;
      
      case 'fillForm':
        response.result = await executeFillForm(tab.id, command, signal);
        break;

      case 'submitForm':
        response.result = await executeSubmitForm(tab.id, command, signal);
        break;
      
      case 'readPage':
        response.result = await executeReadPage(tab.id, command, signal);
        break;

      case 'extractData':
        response.result = await executeExtractData(tab.id, command);
        break;
      
      case 'screenshot':
        response.result = await executeScreenshot(tab.id, command);
        break;
      
      default:
        throw new Error(`Unknown command method: ${command.method}`);
    }

    response.success = true;
    response.executionTimeMs = Date.now() - startTime;

  } catch (error) {
    response.error = error.message;
    if (error instanceof OperationTimeout) response.errorCode = "readiness_timeout";
    response.executionTimeMs = Date.now() - startTime;
    // Form errors can contain website text and field values. Do not log them.
  }

  // Send response back to JARVIS
  if (!signal?.aborted && socket === wsConnection && socket.readyState === WebSocket.OPEN) {
    socket.send(JSON.stringify(response));
  }
}

// Validate before making any privileged browser API call. Script bodies are not a command.
function validateCommand(command) {
  const text = value => typeof value === 'string' && value.trim().length > 0;
  const entries = (value, validateValue) => value !== null && typeof value === 'object' && !Array.isArray(value) &&
    Object.keys(value).length > 0 && Object.entries(value).every(([key, item]) => text(key) && validateValue(item));
  const webUrl = value => {
    if (!text(value)) return false;
    try {
      const url = new URL(value);
      return ['http:', 'https:'].includes(url.protocol) && !url.username && !url.password;
    } catch {
      return false;
    }
  };

  let valid;
  switch (command.method) {
    case 'navigate':
      valid = webUrl(command.url);
      break;
    case 'click':
      valid = text(command.selector) && (command.button === undefined || command.button === 'left');
      break;
    case 'fillForm':
    case 'submitForm':
      valid = webUrl(command.expectedUrl) && entries(command.fields, value => typeof value === 'string') &&
        (command.method === 'fillForm' || command.expectedAction == null || webUrl(command.expectedAction));
      break;
    case 'readPage':
      valid = webUrl(command.expectedUrl) && Number.isInteger(command.maxChars) && command.maxChars >= 1 && command.maxChars <= 20000;
      break;
    case 'extractData':
      valid = entries(command.selectors, text) && ['text', 'html', 'attribute'].includes(command.extractAs ?? 'text') &&
        (command.extractAs !== 'attribute' || text(command.attribute)) &&
        (command.multiple === undefined || typeof command.multiple === 'boolean');
      break;
    case 'screenshot':
      valid = ['png', 'jpeg'].includes(command.format ?? 'png') &&
        (command.quality === undefined || Number.isInteger(command.quality) && command.quality >= 0 && command.quality <= 100) &&
        command.selector == null;
      break;
    default:
      throw new Error('Unknown command method');
  }
  if (!valid || !text(command.id) || !text(command.nonce)) throw new Error('Invalid command arguments');
}

/**
 * Navigate to URL
 */
async function executeNavigate(tabId, command, signal) {
  signal?.throwIfAborted();
  const requestedUrl = new URL(command.url).href;
  let started = false;
  let resolveTab, rejectTab;
  const observed = new Promise((resolve, reject) => { resolveTab = resolve; rejectTab = reject; });

  const updated = (id, change, tab) => {
    if (id !== tabId) return;
    if (change.status === 'loading') started = true;
    if (change.status === 'complete' && (started || tab.url === requestedUrl)) resolveTab(tab);
  };
  const removed = id => { if (id === tabId) rejectTab(new Error('The browser tab was closed.')); };
  const abort = () => rejectTab(signal.reason);
  chrome.tabs.onUpdated.addListener(updated);
  chrome.tabs.onRemoved.addListener(removed);
  signal?.addEventListener('abort', abort, { once: true });
  const timer = setTimeout(() => rejectTab(new OperationTimeout('The tab did not finish navigating in time.')),
    Math.max(1, Math.min(command.timeout ?? 10000, 30000) - 100));
  try {
    const navigation = chrome.tabs.update(tabId, { url: requestedUrl }).then(tab => {
      if (tab?.status === 'complete' && tab.url === requestedUrl && !tab.pendingUrl) resolveTab(tab);
    });
    const [tab] = await Promise.all([observed, navigation]);
    return { url: tab.url, title: tab.title };
  } finally {
    clearTimeout(timer);
    chrome.tabs.onUpdated.removeListener(updated);
    chrome.tabs.onRemoved.removeListener(removed);
    signal?.removeEventListener('abort', abort);
  }
}

/**
 * Click element
 */
async function executeClick(tabId, command) {
  const result = await chrome.scripting.executeScript({
    target: { tabId },
    func: (selector) => {
      const element = document.querySelector(selector);
      if (!element) {
        throw new Error(`Element not found: ${selector}`);
      }
      element.click();
      return { clicked: true, selector };
    },
    args: [command.selector]
  });
  
  return result[0].result;
}

/**
 * Fill form fields
 */
async function executeFillForm(tabId, command, signal) {
  const pageUrl = await requireFormPage(tabId, command);
  signal?.throwIfAborted();
  const waitMs = Math.max(1, Math.min((command.timeout ?? 4000) - 500, 3500));
  const [probe] = await chrome.scripting.executeScript({
    target: { tabId, frameIds: [0] },
    func: formInPage,
    args: ['probe', pageUrl, command.fields, null, null, waitMs]
  });
  signal?.throwIfAborted();
  if (!probe.result?.ready) throw new OperationTimeout('The requested form fields did not become available.');
  await requireFormPage(tabId, command);
  signal?.throwIfAborted();

  const [injected] = await chrome.scripting.executeScript({
    target: { tabId, frameIds: [0] },
    func: formInPage,
    args: ['fill', pageUrl, command.fields]
  });
  // Chrome reports an exception inside the page as an empty result.
  if (!injected.result?.verifiedCount) throw new Error(injected.result?.error || 'The page did not accept the values.');
  return injected.result;
}

async function requireFormPage(tabId, command) {
  if (typeof command.expectedUrl !== 'string') throw new Error('Expected form page is required');
  const targetUrl = new URL(command.expectedUrl);
  if (!['http:', 'https:'].includes(targetUrl.protocol)) throw new Error('Unsupported form page');
  const tab = await chrome.tabs.get(tabId);
  if (!tab.active || tab.url !== targetUrl.href) throw new Error('The form page is not the active browser tab.');
  return targetUrl.href;
}

/**
 * Read the text the page shows. Only the top frame of the expected page is read, and innerText holds
 * neither hidden elements nor what is typed into fields. Waits briefly for scripts to finish writing.
 */
async function executeReadPage(tabId, command, signal) {
  const deadline = Date.now() + Math.max(1, Math.min((command.timeout ?? 4000) - 1000, 3000));
  let page = null, unchanged = 0, failure = null;
  while (unchanged < 2) {
    signal?.throwIfAborted();
    try {
      const pageUrl = await requireFormPage(tabId, command);
      const [injected] = await chrome.scripting.executeScript({
        target: { tabId, frameIds: [0] },
        func: (expectedUrl, maxChars) => {
          if (location.href !== expectedUrl) return null;
          const text = (document.body?.innerText ?? '').replace(/[^\S\n]+/g, ' ').replace(/\s*\n\s*/g, '\n').trim();
          return { text: text.slice(0, maxChars), truncated: text.length > maxChars, ready: document.readyState === 'complete' };
        },
        args: [pageUrl, command.maxChars]
      });
      const seen = injected.result;
      if (!seen) throw new Error('The page changed while it was being read.');
      unchanged = seen.ready && seen.text && seen.text === page?.text ? unchanged + 1 : 0;
      page = seen;
      failure = null;
    } catch (error) {
      // The tab can still be on its way to the page.
      page = null;
      unchanged = 0;
      failure = error;
    }
    if (unchanged < 2 && Date.now() >= deadline) break;
    if (unchanged < 2) await new Promise(resolve => setTimeout(resolve, 300));
  }
  if (!page) throw failure;
  return fitReply(page.text, page.truncated);
}

// JARVIS refuses a message of 8 KB or more, so the text is cut to what fits with room for the rest.
function fitReply(text, truncated) {
  const size = value => new TextEncoder().encode(JSON.stringify(value)).length;
  const whole = text.toWellFormed();
  let low = 0, high = whole.length;
  while (low < high) {
    const middle = Math.ceil((low + high) / 2);
    if (size(whole.slice(0, middle)) <= 7000) low = middle; else high = middle - 1;
  }
  // Half of a two-part character is not valid text.
  if (low < whole.length && /[\uD800-\uDBFF]/.test(whole[low - 1])) low--;
  return { text: whole.slice(0, low), truncated: truncated || low < whole.length };
}

/**
 * Submit the form that holds the filled fields, the way its own submit button would, so the
 * page's scripts, hidden fields and sign-in cookies all take part.
 * Throws only when nothing was sent; otherwise reports whether a result page opened.
 */
async function executeSubmitForm(tabId, command, signal) {
  const pageUrl = await requireFormPage(tabId, command);
  signal?.throwIfAborted();
  let started;
  try {
    const [injected] = await chrome.scripting.executeScript({
      target: { tabId, frameIds: [0] },
      func: formInPage,
      args: ['submit', pageUrl, command.fields, command.expectedAction || null, command.nonce]
    });
    started = injected.result;
  } catch {
    // The page went away while the script ran, so the form may have been sent.
    return { navigated: false };
  }
  // Chrome reports an exception inside the page as an empty result.
  if (!started?.submitted) throw new Error(started?.error || 'The form could not be submitted.');

  const deadline = Date.now() + 10_000;
  let result = { navigated: false };
  while (!signal?.aborted && Date.now() < deadline) {
    await new Promise(resolve => setTimeout(resolve, 250));
    if (signal?.aborted) break;
    try {
      const [injected] = await chrome.scripting.executeScript({
        target: { tabId, frameIds: [0] },
        injectImmediately: true,
        func: nonce => window.__jarvisSubmitted === nonce ? null : {
          navigated: true,
          ready: document.readyState !== 'loading',
          status: performance.getEntriesByType('navigation')[0]?.responseStatus || 0
        },
        args: [command.nonce]
      });
      if (injected.result) result = injected.result;
      if (result.ready) break;
    } catch {
      // Between pages, or the browser is showing its own error page.
    }
  }
  return result;
}

// Runs inside the page, so it cannot use anything outside itself. "fill" enters the values;
// "submit" checks they are still there and submits. Form properties are read through the DOM
// because a field named "action" or "submit" hides the form's own property.
function formInPage(mode, expectedUrl, fields, expectedAction, nonce, waitMs) {
  const simple = text => String(text ?? '').toLowerCase().replace(/[^\p{L}\p{N}]+/gu, ' ').trim();
  const YES = ['yes', 'true', 'on', 'checked', 'ticked', 'selected', '1'];
  const NO = ['no', 'false', 'off', 'unchecked', 'unticked', '0'];
  const shown = element => element.getClientRects().length > 0 && getComputedStyle(element).visibility === 'visible';
  const isChoice = element => element.type === 'radio' || element.type === 'checkbox';
  const labelOf = element => Array.from(element.labels || []).map(label => {
    const copy = label.cloneNode(true);
    copy.querySelectorAll('select, textarea, button, input, datalist').forEach(inner => inner.remove());
    return copy.textContent.trim();
  }).join(' ').trim() || element.getAttribute('aria-label') || '';

  // A question on the form: one control, or all radio buttons or tick boxes that share a name.
  const findQuestions = () => {
    const questions = [];
    for (const element of document.querySelectorAll('input, textarea, select')) {
      const typed = element instanceof HTMLTextAreaElement || ['text', 'email', 'tel', 'url', 'search', 'number',
        'date', 'time', 'month', 'week', 'datetime-local'].includes(element.type);
      if (!element.form || element.matches(':disabled') || element.readOnly && typed ||
          !(typed || isChoice(element) || element instanceof HTMLSelectElement) ||
          // Styled choices are often hidden behind their label.
          !(shown(element) || isChoice(element) && Array.from(element.labels || []).some(shown))) continue;
      const group = isChoice(element) && element.name && questions.find(question =>
        question.elements[0].type === element.type && question.elements[0].name === element.name && question.elements[0].form === element.form);
      if (group) group.elements.push(element);
      else questions.push({ elements: [element] });
    }
    return questions;
  };

  const locate = (questions, key) => {
    // Without spaces, so "email address" finds "E-mail address".
    const compact = text => simple(text).replaceAll(' ', '');
    const name = compact(key);
    const yesNo = YES.concat(NO).includes(simple(fields[key]));
    const heading = question => isChoice(question.elements[0])
      ? question.elements[0].closest('fieldset')?.querySelector('legend')?.textContent : null;
    const attempts = [
      question => question.elements.some(element => element.name === key || element.id === key),
      question => [question.elements[0].name, heading(question), ...(question.elements.length === 1
        ? [question.elements[0].id, labelOf(question.elements[0]), question.elements[0].getAttribute('placeholder')] : [])]
        .some(text => name && compact(text) === name),
      // Part of the name is enough only for choices, where the value must match too. A text box
      // would take anything, so "address" must not end up in "E-mail address".
      question => (isChoice(question.elements[0]) || question.elements[0] instanceof HTMLSelectElement) &&
        [heading(question), question.elements.length === 1 && labelOf(question.elements[0])]
          .some(text => name && text && ` ${simple(text)} `.includes(` ${simple(key)} `))
    ];
    for (const matches of attempts) {
      const found = questions.filter(matches);
      if (found.length > 1) throw new Error(`More than one field is called "${key}".`);
      if (found.length === 1) {
        // The id of one radio button or tick box with yes or no means exactly that one.
        const single = yesNo && found[0].elements.length > 1 && found[0].elements.filter(element => element.id === key);
        return single?.length === 1 ? { elements: single } : found[0];
      }
    }
    // "bacon: yes" names a choice rather than its question.
    const choices = yesNo ? questions.filter(question => isChoice(question.elements[0])).flatMap(question => question.elements)
      .filter(element => name && [element.value, labelOf(element)].some(text => compact(text) === name)) : [];
    if (choices.length === 1) return { elements: choices };
    const names = questions.map(question => (heading(question) || (question.elements.length === 1 && labelOf(question.elements[0])) ||
      question.elements[0].name || question.elements[0].id).replace(/[\s:*]+$/, '').trim()).filter(Boolean);
    throw new Error(`I couldn't find a field called "${key}" that I can fill.` +
      (names.length ? ` The fields are: ${names.slice(0, 12).join(', ')}${names.length > 12 ? '…' : ''}.` : ''));
  };

  // What has to be true of the page once this value is entered: [element, property, value] each.
  const plan = (question, key, value) => {
    const [element] = question.elements;
    const list = element instanceof HTMLSelectElement;
    if (!list && !isChoice(element)) return [[element, 'value', String(value ?? '')]];

    const wanted = simple(value);
    const single = !list && question.elements.length === 1;
    if (single && YES.includes(wanted)) return [[element, 'checked', true]];
    if (single && (NO.includes(wanted) || !wanted) && element.type === 'checkbox') return [[element, 'checked', false]];

    const choices = (list ? Array.from(element.options).filter(option => !option.disabled) : question.elements)
      .map(target => ({ target, names: list ? [target.text, target.value] : [labelOf(target), target.value] }));
    const pick = text => {
      const sought = simple(text);
      const exact = choices.filter(choice => choice.names.some(name => simple(name) === sought));
      const found = exact.length ? exact : choices.filter(choice => sought && ` ${simple(choice.names[0])} `.includes(` ${sought} `));
      return found.length === 1 ? found[0].target : null;
    };
    const several = list ? element.multiple : element.type === 'checkbox';
    let picked = [pick(value)];
    if (!picked[0] && several) picked = String(value).split(/[,;&]|\band\b/i).filter(part => simple(part)).map(pick);
    if (!picked.length || picked.includes(null)) {
      const names = choices.map(choice => (choice.names[0] || choice.names[1]).trim()).filter(Boolean);
      throw new Error(`"${key}" has no single choice matching "${value}". The choices are: ${names.slice(0, 12).join(', ')}${names.length > 12 ? '…' : ''}.`);
    }
    return picked.map(target => [target, list ? 'selected' : 'checked', true]);
  };

  const notify = element => {
    // Pages built with React, Angular and similar only notice a value that arrives with events.
    element.dispatchEvent(new Event('input', { bubbles: true }));
    element.dispatchEvent(new Event('change', { bubbles: true }));
  };
  const enter = ([element, property, value]) => {
    if (element[property] === value) return;
    // A click runs the page's own handlers and clears the other radio buttons.
    if (property === 'checked') element.click();
    else {
      element[property] = value;
      notify(property === 'selected' ? element.closest('select') : element);
    }
  };
  const holds = ([element, property, value]) => element[property] === value;

  const resolveFields = () => {
    const steps = [];
    if (window.location.href !== expectedUrl) throw new Error('The form page changed.');
    const questions = findQuestions();
    const used = new Set();
    for (const [key, value] of Object.entries(fields)) {
      for (const step of plan(locate(questions, key), key, value)) {
        if (used.has(step[0])) throw new Error(`"${key}" was given twice.`);
        used.add(step[0]);
        steps.push(step);
      }
    }
    const forms = new Set(steps.map(([element]) => element.form ?? element.closest('select').form));
    if (forms.size !== 1) throw new Error('Those fields are not all in one form.');
    const [form] = forms;
    return { steps, form };
  };

  if (mode === 'probe') {
    return new Promise(resolve => {
      function finish(ready) {
        observer.disconnect();
        clearTimeout(timer);
        resolve({ ready });
      }

      function inspect() {
        if (window.location.href !== expectedUrl) {
          finish(false);
          return;
        }
        try {
          resolveFields();
          finish(true);
        } catch {
          // The controls can still be rendered or enabled by the page.
        }
      }

      const observer = new MutationObserver(inspect);
      observer.observe(document.documentElement, { childList: true, subtree: true, attributes: true, characterData: true });
      const timer = setTimeout(() => finish(false), waitMs);
      inspect();
    });
  }

  let steps, form;
  try {
    ({ steps, form } = resolveFields());
  } catch (error) {
    return { submitted: false, error: error.message };
  }

  if (mode === 'fill') {
    const before = Array.from(document.querySelectorAll('input, textarea, option')).filter(element => element.type !== 'file')
      .map(element => [element, element instanceof HTMLOptionElement ? 'selected' : isChoice(element) ? 'checked' : 'value'])
      .map(([element, property]) => [element, property, element[property]]);
    steps.forEach(enter);
    const lost = steps.find(step => !holds(step));
    if (!lost) return { verifiedCount: Object.keys(fields).length };
    const touched = new Set(steps.map(([element]) => element.form ?? element.closest('select').form));
    before.filter(([element]) => touched.has(element.form ?? element.closest('select')?.form))
      .filter(step => !holds(step)).forEach(step => step[1] === 'value' ? enter(step) : (step[0][step[1]] = step[2]));
    const field = lost[0] instanceof HTMLOptionElement ? lost[0].closest('select') : lost[0];
    return { error: `The page did not accept "${lost[1] === 'value' ? lost[2] : field.name}"${lost[1] === 'value' ? ` for "${field.name || field.id}"` : ''}. I left the form as it was.` };
  }

  const refuse = error => ({ submitted: false, error });
  if (!steps.every(holds)) return refuse('The form no longer holds the values I filled. Fill it again first.');
  const own = Array.from(document.querySelectorAll('input, textarea, select, button')).filter(element => element.form === form);
  const buttons = own.filter(element => element.type === 'submit' || element.type === 'image');
  if (buttons.length > 1) return refuse('The form has more than one submit button. Press the right one yourself.');
  const [button] = buttons;
  if (button?.matches(':disabled')) return refuse('The submit button is disabled. Check the page for missing information.');

  const action = new URL(button?.getAttribute('formaction') || form.getAttribute('action') || expectedUrl, document.baseURI);
  if (action.origin !== window.location.origin) return refuse('The form sends its data to a different site.');
  if (expectedAction && action.href !== expectedAction) return refuse('The form sends its data to a different address than requested.');

  const skipsValidation = form.hasAttribute('novalidate') || button?.hasAttribute('formnovalidate');
  const invalid = own.filter(element => element.willValidate && !element.validity.valid);
  if (!skipsValidation && invalid.length)
    return refuse(`The form still needs: ${[...new Set(invalid.map(element => labelOf(element) || element.name || element.id || element.type))].slice(0, 8).join(', ')}.`);

  window.__jarvisSubmitted = nonce;
  // After this result is returned, because submitting can replace the page at once.
  setTimeout(() => HTMLFormElement.prototype.requestSubmit.call(form, button), 0);
  return { submitted: true };
}

/**
 * Extract data from page
 */
async function executeExtractData(tabId, command) {
  const result = await chrome.scripting.executeScript({
    target: { tabId },
    func: (selectors, extractAs, attribute, multiple) => {
      const data = Object.create(null);
      
      for (const [key, selector] of Object.entries(selectors)) {
        if (multiple) {
          const elements = Array.from(document.querySelectorAll(selector));
          data[key] = elements.map(el => {
            if (extractAs === 'text') return el.textContent.trim();
            if (extractAs === 'html') return el.innerHTML;
            if (extractAs === 'attribute') return el.getAttribute(attribute);
            return null;
          });
        } else {
          const element = document.querySelector(selector);
          if (element) {
            if (extractAs === 'text') data[key] = element.textContent.trim();
            else if (extractAs === 'html') data[key] = element.innerHTML;
            else if (extractAs === 'attribute') data[key] = element.getAttribute(attribute);
          } else {
            data[key] = null;
          }
        }
      }
      
      return {
        data,
        extractedAt: new Date().toISOString(),
        url: window.location.href
      };
    },
    args: [command.selectors, command.extractAs || 'text', command.attribute || null, command.multiple || false]
  });
  
  return result[0].result;
}

/**
 * Capture screenshot
 */
async function executeScreenshot(tabId, command) {
  const dataUrl = await chrome.tabs.captureVisibleTab(null, {
    format: command.format || 'png',
    quality: command.quality || 90
  });
  
  // Get dimensions from data URL (basic implementation)
  return {
    dataUrl,
    format: command.format || 'png',
    width: 0,  // Browser doesn't provide dimensions directly
    height: 0
  };
}

/**
 * Get browser connection info
 */
async function getConnectionInfo() {
  return {
    browserName: 'Chrome', // or Edge based on user agent
    browserVersion: navigator.userAgent.match(/Chrome\/(\d+)/)?.[1] || 'unknown',
    extensionVersion: chrome.runtime.getManifest().version,
    sessionId: sessionId
  };
}

/**
 * Generate unique session ID
 */
function generateSessionId() {
  return `session_${Date.now()}_${Math.random().toString(36).substr(2, 9)}`;
}

/**
 * Update extension badge
 */
function updateBadge(state) {
  const colors = {
    'connected': '#4CAF50',
    'disconnected': '#9E9E9E',
    'error': '#F44336',
    'connecting': '#FF9800'
  };
  
  const texts = {
    'connected': 'ON',
    'disconnected': '',
    'error': '!',
    'connecting': '...'
  };
  
  chrome.action.setBadgeBackgroundColor({ color: colors[state] || '#9E9E9E' });
  chrome.action.setBadgeText({ text: texts[state] || '' });
}

/**
 * Message handler from popup
 */
chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (sender.id !== chrome.runtime.id || sender.url !== chrome.runtime.getURL('popup.html')) return;
  if (message.action === 'connect') {
    connectToJarvis(message.token);
    sendResponse({ success: true });
  } else if (message.action === 'disconnect') {
    disconnect();
    sendResponse({ success: true });
  } else if (message.action === 'getStatus') {
    sendResponse({ 
      state: connectionState,
      sessionId: sessionId
    });
  }
  return true; // Keep message channel open for async response
});

// Initialize
updateBadge('disconnected');
console.log('[JARVIS] Browser bridge extension loaded');
