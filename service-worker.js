const NATIVE_HOST = "com.openai.pattern_sequencer";
let nativePort = null;
let activeTabId = null;
let patternsCache = null;

async function loadPatterns() {
  if (patternsCache) return patternsCache;
  const indexResponse = await fetch(chrome.runtime.getURL("patterns/index.json"));
  if (!indexResponse.ok) throw new Error("No se pudo leer patterns/index.json");
  const index = await indexResponse.json();
  if (!Array.isArray(index.patterns) || index.patterns.length === 0) {
    throw new Error("No hay patrones registrados");
  }

  const patterns = [];
  for (const entry of index.patterns) {
    if (!entry || typeof entry.id !== "string" || typeof entry.name !== "string" ||
        typeof entry.file !== "string" || !entry.file.startsWith("patterns/") ||
        !entry.file.endsWith(".json")) {
      throw new Error("Entrada inválida en patterns/index.json");
    }
    const response = await fetch(chrome.runtime.getURL(entry.file));
    if (!response.ok) throw new Error(`No se pudo leer ${entry.file}`);
    const pattern = await response.json();
    if (pattern.id !== entry.id || !Array.isArray(pattern.actions) || pattern.actions.length === 0) {
      throw new Error(`El patrón ${entry.name} tiene una estructura inválida`);
    }
    patterns.push({ id: entry.id, name: entry.name, actions: pattern.actions });
  }
  patternsCache = patterns;
  return patterns;
}

function sendToTab(tabId, message) {
  if (!Number.isInteger(tabId)) return;
  chrome.tabs.sendMessage(tabId, message).catch(() => {});
}

function disconnectNative() {
  const oldPort = nativePort;
  nativePort = null;
  if (oldPort) {
    try { oldPort.disconnect(); } catch {}
  }
}

function connectNative(tabId) {
  if (nativePort) {
    if (activeTabId !== tabId) throw new Error("Ya hay una secuencia ejecutándose en otra pestaña");
    return nativePort;
  }

  activeTabId = tabId;
  const port = chrome.runtime.connectNative(NATIVE_HOST);
  nativePort = port;

  port.onMessage.addListener((message) => {
    const targetTab = activeTabId;
    if (message?.type === "CANCELLED" || message?.type === "FINISHED" || message?.type === "ERROR") {
      sendToTab(targetTab, { type: "NATIVE_STATUS", status: message.type, message: message.message || "" });
      activeTabId = null;
      disconnectNative();
    }
  });

  port.onDisconnect.addListener(() => {
    const targetTab = activeTabId;
    const error = chrome.runtime.lastError?.message || "No se pudo conectar con el componente local";
    nativePort = null;
    activeTabId = null;
    sendToTab(targetTab, { type: "NATIVE_STATUS", status: "ERROR", message: error });
  });

  return port;
}

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  (async () => {
    if (message?.type === "GET_PATTERNS") {
      return { ok: true, patterns: await loadPatterns() };
    }

    const tabId = sender?.tab?.id;
    if (!Number.isInteger(tabId)) throw new Error("No se identificó la pestaña activa");

    if (message?.type === "RUN_PATTERN") {
      if (!sender.url || !/^https?:\/\//i.test(sender.url)) {
        throw new Error("La extensión solo funciona en páginas web http o https");
      }
      const count = Number(message.count);
      if (!Number.isSafeInteger(count) || count < 1 || count > 1000000) {
        throw new Error("La cantidad de repeticiones no es válida");
      }
      const patterns = await loadPatterns();
      const pattern = patterns.find((item) => item.id === message.patternId);
      if (!pattern) throw new Error("No se encontró el patrón seleccionado");

      const port = connectNative(tabId);
      port.postMessage({
        type: "START",
        count,
        actions: pattern.actions
      });
      return { ok: true };
    }

    if (message?.type === "CANCEL_PATTERN") {
      if (nativePort && activeTabId === tabId) {
        nativePort.postMessage({ type: "CANCEL" });
      }
      return { ok: true };
    }

    throw new Error("Mensaje desconocido");
  })().then(sendResponse).catch((error) => {
    sendResponse({ ok: false, error: error?.message || String(error) });
  });
  return true;
});
