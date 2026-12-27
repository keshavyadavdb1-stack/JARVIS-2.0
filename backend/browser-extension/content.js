/**
 * JARVIS Browser Bridge - Content Script
 * Runs in the context of web pages for advanced DOM manipulation.
 * Currently minimal, most work done via chrome.scripting API in background.
 */

// Marker to indicate JARVIS extension is present
window.__JARVIS_BRIDGE_LOADED__ = true;

// Listen for messages from background script (future use)
chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  // Future: handle complex DOM operations here
  sendResponse({ received: true });
  return true;
});

console.log('[JARVIS] Content script loaded');
