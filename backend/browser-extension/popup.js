/**
 * JARVIS Browser Bridge - Popup UI Script
 */

const statusDiv = document.getElementById('status');
const statusText = document.getElementById('status-text');
const tokenInput = document.getElementById('token');
const connectBtn = document.getElementById('connect-btn');
const disconnectBtn = document.getElementById('disconnect-btn');
const sessionInfo = document.getElementById('session-info');
const sessionId = document.getElementById('session-id');

// Load saved token
chrome.storage.session.get(['authToken'], (result) => {
  if (result.authToken) {
    tokenInput.value = result.authToken;
  }
});

// Update status on popup open
updateStatus();

// Connect button
connectBtn.addEventListener('click', async () => {
  const token = tokenInput.value.trim();
  
  if (!token) {
    alert('Please enter an auth token');
    return;
  }

  // Save token
  await chrome.storage.session.set({ authToken: token });

  // Send connect message to background
  chrome.runtime.sendMessage({ 
    action: 'connect', 
    token: token 
  }, (response) => {
    if (response?.success) {
      // Wait a bit for connection to establish
      setTimeout(updateStatus, 500);
    }
  });
});

// Disconnect button
disconnectBtn.addEventListener('click', () => {
  chrome.runtime.sendMessage({ action: 'disconnect' }, (response) => {
    if (response?.success) {
      updateStatus();
    }
  });
});

// Update status display
function updateStatus() {
  chrome.runtime.sendMessage({ action: 'getStatus' }, (response) => {
    if (chrome.runtime.lastError || !response) return;
    const state = response.state;
    const sessId = response.sessionId;

    // Update status div
    statusDiv.className = `status ${state}`;
    
    // Update status text
    const statusTexts = {
      'connected': 'Connected to JARVIS',
      'disconnected': 'Disconnected',
      'connecting': 'Connecting...',
      'error': 'Connection Error'
    };
    statusText.textContent = statusTexts[state] || 'Unknown';

    // Update buttons
    connectBtn.disabled = state === 'connected' || state === 'connecting';
    disconnectBtn.disabled = state === 'disconnected';

    // Show session info
    if (state === 'connected' && sessId) {
      sessionId.textContent = sessId;
      sessionInfo.style.display = 'block';
    } else {
      sessionInfo.style.display = 'none';
    }
  });
}

// Auto-refresh status every 2 seconds
setInterval(updateStatus, 2000);
