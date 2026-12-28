# JARVIS Browser Bridge

This optional Chromium extension connects a browser profile to the Windows host over an authenticated WebSocket on `localhost:8765`. The [manifest](manifest.json) requests access to tabs, scripting, storage and HTTP/HTTPS sites. Use a dedicated test profile when trying browser automation.

> **Experimental in v0.8.0.** In a Brave session the extension connected, but page commands returned “no page content is available”. The cause has not been confirmed. A connected indicator verifies pairing only. Use synthetic data and check every result on the page.

## Pair the extension

1. With JARVIS closed, enable `BrowserBridge:Enabled` in the host configuration for a dedicated test profile. Start the JARVIS host. Open the extensions page in Brave, Chrome or Edge and enable **Developer mode**.
2. Choose **Load unpacked**. Select the folder containing this extension’s `manifest.json`. In a Windows package, look for `browser-extension` beside `JARVIS.exe`. In a source checkout, use `backend/browser-extension`.
3. In the JARVIS tray menu, select **Copy Browser Pairing Token**. Paste the token into the extension popup and select **Connect**.
4. Check the connection indicator. The extension uses browser-session storage for the token. Pair again with a fresh token after restarting the host. Keep tokens out of screenshots and logs.

## Check the page separately

Pairing confirms a connection to the host. To check page interaction, use a disposable form with a uniquely named field and synthetic data.

1. Ask JARVIS to navigate to the form URL. Keep that exact tab active.
2. Request a fill using the field’s name and an invented value.
3. Compare the visible value with the request. A staged value represents prepared data. Check that the page retains the value before taking any further action.
4. Finish the exercise without submitting the form.

If the page result differs from the request, check the URL, active tab, extension site permissions and field names. Reload the extension after changing its files. Disconnect and disable the extension when finished. Close JARVIS and restore the bridge setting to `false`.

## Development

Run these commands from the repository root.

```powershell
node --test backend/browser-extension/tests/pairing.test.cjs
dotnet test backend/tests/JARVIS.BrowserBridge.Tests -c Release
```

[Host bridge](../src/JARVIS.BrowserBridge/BrowserBridgeServer.cs) · [Form handler](../src/JARVIS.CapabilityPlatform/Handlers/FillWebFormHandler.cs) · [Data handling](../../docs/privacy.md)
