// Halo Bar Website Tracking — Background Service Worker
// Tracks active tab domain changes and sends them to the native messaging host.

const HOST_NAME = "com.halobar.websitetracking";

let connected = false;
let port = null;

// ── Native messaging connection ──────────────────────────────────────────

function connectToHost() {
  try {
    port = chrome.runtime.connectNative(HOST_NAME);
    connected = true;

    port.onDisconnect.addListener(() => {
      connected = false;
      port = null;
      // Reconnect after a short delay.
      setTimeout(connectToHost, 3000);
    });

    port.onMessage.addListener((message) => {
      // Host can send acknowledgments or commands here.
    });
  } catch (e) {
    connected = false;
    port = null;
    setTimeout(connectToHost, 3000);
  }
}

function sendToHost(data) {
  if (!connected || !port) return;
  try {
    port.postMessage(data);
  } catch (e) {
    connected = false;
    port = null;
    setTimeout(connectToHost, 3000);
  }
}

// ── Tab tracking ─────────────────────────────────────────────────────────

function extractDomain(url) {
  try {
    const u = new URL(url);
    let host = u.hostname.toLowerCase();
    if (host.startsWith("www.")) host = host.substring(4);
    return host;
  } catch {
    return null;
  }
}

let detectedBrowser = null;

async function detectBrowser() {
  if (detectedBrowser) return detectedBrowser;
  const ua = navigator.userAgent.toLowerCase();
  if (ua.includes("edg/")) { detectedBrowser = "edge"; return detectedBrowser; }
  if (ua.includes("opr/") || ua.includes("opera")) { detectedBrowser = "opera"; return detectedBrowser; }
  if (ua.includes("vivaldi")) { detectedBrowser = "vivaldi"; return detectedBrowser; }
  // Brave strips "brave" from UA — check navigator.brave instead.
  try {
    if (navigator.brave && await navigator.brave.isBrave()) {
      detectedBrowser = "brave";
      return detectedBrowser;
    }
  } catch {}
  detectedBrowser = "chrome";
  return detectedBrowser;
}

// Detect browser on load (async, but cached after first call).
detectBrowser();

async function reportTab(tab) {
  if (!tab || !tab.url || !tab.active) return;

  // Skip chrome://, edge://, about: pages.
  const url = tab.url;
  if (url.startsWith("chrome://") || url.startsWith("edge://") ||
      url.startsWith("about:") || url.startsWith("chrome-extension://") ||
      url.startsWith("file://") || url.startsWith("data:")) {
    return;
  }

  const domain = extractDomain(url);
  if (!domain || domain.length < 2) return;

  const browser = await detectBrowser();
  sendToHost({
    domain: domain,
    browser: browser,
    timestamp: Date.now()
  });
}

// ── Event listeners ──────────────────────────────────────────────────────

// Tab activated (user switches tabs).
chrome.tabs.onActivated.addListener(async (activeInfo) => {
  try {
    const tab = await chrome.tabs.get(activeInfo.tabId);
    reportTab(tab);
  } catch {}
});

// Tab updated (navigation, page load).
chrome.tabs.onUpdated.addListener((tabId, changeInfo, tab) => {
  if (changeInfo.status === "complete" || changeInfo.url) {
    // Only report if this tab is active.
    if (tab.active) {
      reportTab(tab);
    }
  }
});

// Window focus changed — report the active tab of the newly focused window.
chrome.windows.onFocusChanged.addListener(async (windowId) => {
  if (windowId === chrome.windows.WINDOW_ID_NONE) return;
  try {
    const [tab] = await chrome.tabs.query({ active: true, windowId });
    if (tab) reportTab(tab);
  } catch {}
});

// ── Start connection ─────────────────────────────────────────────────────

connectToHost();

// Report the current active tab on startup.
chrome.tabs.query({ active: true, currentWindow: true }, (tabs) => {
  if (tabs[0]) reportTab(tabs[0]);
});
