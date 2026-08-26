// Halo Bar Website Tracking — Popup Script
// Shows connection status to the native messaging host.

const HOST_NAME = "com.halobar.websitetracking";

const statusDot = document.getElementById("statusDot");
const statusText = document.getElementById("statusText");
const hintText = document.getElementById("hintText");

let hostFound = false;

// Try to connect to the native host.
try {
  const port = chrome.runtime.connectNative(HOST_NAME);

  port.onDisconnect.addListener(() => {
    const error = chrome.runtime.lastError;
    if (hostFound) {
      // Host was found and ran — that's a success.
      setConnected(true);
    } else if (error && error.message) {
      if (error.message.includes("Specified native messaging host not found")) {
        setConnected(false);
        hintText.textContent = "Native host not found. Enable website tracking in Halo Bar Settings, then reload this extension.";
      } else {
        setConnected(false);
        hintText.textContent = "Error: " + error.message;
      }
    } else {
      setConnected(false);
      hintText.textContent = "Could not connect to Halo Bar. Make sure the app is running.";
    }
  });

  // If the host sends any message back, it's alive and connected.
  port.onMessage.addListener((msg) => {
    hostFound = true;
    setConnected(true);
    port.disconnect();
  });

  // Send a ping to verify the host is alive.
  port.postMessage({ domain: "__ping__", browser: "popup", timestamp: Date.now() });
} catch (e) {
  setConnected(false);
  hintText.textContent = "Error: " + (e.message || e.toString());
}

function setConnected(state) {
  statusDot.className = "dot " + (state ? "connected" : "disconnected");
  statusText.textContent = state ? "Connected to Halo Bar" : "Not connected";
  if (state) {
    hintText.textContent = "Website usage is being tracked. You can close this popup.";
  }
}
