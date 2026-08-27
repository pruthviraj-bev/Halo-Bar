// Halo Bar Website Tracking — Background Service Worker
// Tracks active tab domain changes and sends them to the native messaging host.

const HOST_NAME = "com.halobar.websitetracking";

let connected = false;
let port = null;
let focusedWindowId = chrome.windows.WINDOW_ID_NONE;
let isUserIdle = false; // true when no OS input for 5 minutes

// ── Native messaging connection ──────────────────────────────────────────

function connectToHost() {
  try {
    port = chrome.runtime.connectNative(HOST_NAME);
    connected = true;

    port.onDisconnect.addListener(() => {
      connected = false;
      port = null;
      setTimeout(connectToHost, 3000);
    });

    port.onMessage.addListener(() => {});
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

// ── Browser detection ────────────────────────────────────────────────────
// Detected once at startup and cached.

let browserName = "chrome"; // default

async function initBrowserDetection() {
  const ua = navigator.userAgent.toLowerCase();
  if (ua.includes("edg/")) { browserName = "edge"; return; }
  if (ua.includes("opr/") || ua.includes("opera")) { browserName = "opera"; return; }
  if (ua.includes("vivaldi")) { browserName = "vivaldi"; return; }
  // Brave strips "brave" from UA. Check multiple signals:
  // 1. navigator.brave object exists (Brave injects it even in service workers)
  // 2. chrome.runtime.getBrowserInfo() reports "Brave"
  try {
    if (navigator.brave) {
      browserName = "brave";
      return;
    }
  } catch {}
  try {
    const info = await chrome.runtime.getBrowserInfo();
    if (info && info.name && info.name.toLowerCase().includes("brave")) {
      browserName = "brave";
      return;
    }
  } catch {}
  // Fallback: check if window.chrome has Brave-specific properties
  try {
    if (window.chrome && window.chrome.brave) {
      browserName = "brave";
      return;
    }
  } catch {}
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

function reportTab(tab) {
  if (!tab || !tab.url) return;
  // Don't report when idle — mirrors the 5-min idle cutoff in AppUsageService.
  if (isUserIdle) return;
  // Only track the active tab in the currently focused window.
  // tab.active can be missing from partial onUpdated objects, so also
  // verify the tab belongs to the focused window.
  if (!tab.active) return;
  if (focusedWindowId !== chrome.windows.WINDOW_ID_NONE &&
      tab.windowId !== focusedWindowId) return;

  const url = tab.url;
  if (url.startsWith("chrome://") || url.startsWith("edge://") ||
      url.startsWith("brave://") || url.startsWith("about:") ||
      url.startsWith("chrome-extension://") ||
      url.startsWith("file://") || url.startsWith("data:")) {
    return;
  }

  const domain = extractDomain(url);
  if (!domain || domain.length < 2) return;

  sendToHost({
    domain: domain,
    browser: browserName,
    timestamp: Date.now()
  });
}

// ── Event listeners ──────────────────────────────────────────────────────

chrome.tabs.onActivated.addListener(async (activeInfo) => {
  try {
    const tab = await chrome.tabs.get(activeInfo.tabId);
    reportTab(tab);
  } catch {}
});

chrome.tabs.onUpdated.addListener((tabId, changeInfo, tab) => {
  if (changeInfo.status === "complete" || changeInfo.url) {
    if (tab.active) {
      reportTab(tab);
    }
  }
});

chrome.windows.onFocusChanged.addListener(async (windowId) => {
  // Track which window is focused so we only report tabs from that window.
  focusedWindowId = windowId;
  if (windowId === chrome.windows.WINDOW_ID_NONE) return;
  try {
    const [tab] = await chrome.tabs.query({ active: true, windowId });
    if (tab) reportTab(tab);
  } catch {}
});

// ── Idle detection ──────────────────────────────────────────────────────
// Stops reporting after 5 minutes of no OS input (keyboard/mouse),
// matching the idle cutoff in AppUsageService.

const IDLE_TIMEOUT_SECONDS = 600; // 10 minutes

chrome.idle.onStateChanged.addListener((newState) => {
  isUserIdle = (newState === "idle" || newState === "locked");
});

// ── Start ────────────────────────────────────────────────────────────────

(async () => {
  await initBrowserDetection();
  connectToHost();
  // Initialize idle state.
  try {
    const state = await chrome.idle.queryState(IDLE_TIMEOUT_SECONDS);
    isUserIdle = (state === "idle" || state === "locked");
  } catch {}
  // Initialize focused window and report its active tab.
  try {
    const win = await chrome.windows.getCurrent({ populate: false });
    focusedWindowId = win.id;
  } catch {}
  chrome.tabs.query({ active: true, currentWindow: true }, (tabs) => {
    if (tabs[0]) reportTab(tabs[0]);
  });
})();
