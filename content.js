(() => {
  if (window.top !== window) return;
  if (window.__patternSequencerInstalled) return;
  window.__patternSequencerInstalled = true;

  let patterns = [];
  let patternsLoaded = false;
  let cardHost = null;
  let shadow = null;
  let patternSelect = null;
  let repeatInput = null;
  let statusLine = null;
  let previousFocus = null;
  let selectedId = null;
  let repeatValue = "1";
  let running = false;
  const patternsPromise = chrome.runtime.sendMessage({ type: "GET_PATTERNS" })
    .then((response) => {
      if (!response?.ok) throw new Error(response?.error || "No se pudieron cargar los patrones");
      patterns = response.patterns;
      patternsLoaded = true;
      if (cardHost) populateCard();
    });
  patternsPromise.catch((error) => console.error("Secuenciador:", error));

  function send(message) {
    return chrome.runtime.sendMessage(message).then((response) => {
      if (!response?.ok) throw new Error(response?.error || "Error de comunicación con la extensión");
      return response;
    });
  }

  function buildCard() {
    if (cardHost) return;
    previousFocus = document.activeElement;
    cardHost = document.createElement("div");
    cardHost.id = "__pattern-sequencer-card";
    cardHost.style.all = "initial";
    cardHost.style.position = "fixed";
    cardHost.style.zIndex = "2147483647";
    cardHost.style.top = "3vh";
    cardHost.style.right = "3vw";
    cardHost.style.width = "32vw";
    cardHost.style.minWidth = "300px";
    cardHost.style.maxWidth = "520px";
    cardHost.style.transform = "scale(1.2)";
    cardHost.style.transformOrigin = "top right";
    cardHost.style.display = "block";

    shadow = cardHost.attachShadow({ mode: "closed" });
    const style = document.createElement("style");
    style.textContent = `
      :host { all: initial; }
      .card {
        box-sizing: border-box; width: 100%; padding: clamp(18px, 1.8vw, 28px);
        display: grid; gap: clamp(13px, 1.25vw, 20px);
        color: #20242b; background: #fff;
        border: 1px solid rgba(20, 28, 40, .18); border-radius: 12px;
        box-shadow: 0 12px 38px rgba(0,0,0,.28);
        font: clamp(14px, 1.05vw, 18px)/1.4 system-ui, -apple-system, "Segoe UI", sans-serif;
      }
      label { display: grid; gap: 7px; color: #424b57; font-size: .95em; font-weight: 650; }
      select, input {
        box-sizing: border-box; width: 100%; height: clamp(44px, 3.2vw, 54px);
        padding: 0 12px; color: #17202b; background: #fff;
        border: 1px solid #c9d0d9; border-radius: 7px;
        font: inherit; outline: none;
      }
      select:focus, input:focus { border-color: #3977d5; box-shadow: 0 0 0 3px rgba(57,119,213,.16); }
      select:disabled, input:disabled { opacity: .65; }
      .status { color: #245c33; font-size: .95em; font-weight: 650; }
      .status[hidden] { display: none; }
      @media (max-width: 700px) {
        .card { width: 100%; }
      }
    `;

    const card = document.createElement("div");
    card.className = "card";

    const patternLabel = document.createElement("label");
    patternLabel.textContent = "Patrón";
    patternSelect = document.createElement("select");
    patternSelect.disabled = true;
    patternLabel.appendChild(patternSelect);

    const repeatLabel = document.createElement("label");
    repeatLabel.textContent = "Cantidad de repeticiones";
    repeatInput = document.createElement("input");
    repeatInput.type = "number";
    repeatInput.min = "1";
    repeatInput.max = "1000000";
    repeatInput.step = "1";
    repeatInput.value = repeatValue;
    repeatInput.disabled = true;
    repeatLabel.appendChild(repeatInput);

    statusLine = document.createElement("div");
    statusLine.className = "status";
    statusLine.hidden = true;

    card.append(patternLabel, repeatLabel, statusLine);
    shadow.append(style, card);
    (document.documentElement || document.body).appendChild(cardHost);

    patternSelect.addEventListener("change", () => { selectedId = patternSelect.value; });
    repeatInput.addEventListener("input", () => { repeatValue = repeatInput.value; });
    if (patternsLoaded) populateCard();
  }

  function populateCard() {
    if (!cardHost || !patternSelect || !repeatInput) return;
    patternSelect.replaceChildren();
    for (const pattern of patterns) {
      const option = document.createElement("option");
      option.value = pattern.id;
      option.textContent = pattern.name;
      patternSelect.appendChild(option);
    }
    if (!patterns.some((item) => item.id === selectedId)) selectedId = patterns[0]?.id || null;
    patternSelect.value = selectedId || "";
    repeatInput.value = repeatValue;
    patternSelect.disabled = false;
    repeatInput.disabled = false;
    patternSelect.focus({ preventScroll: true });
  }

  function openCard() {
    if (cardHost || running) return;
    buildCard();
    if (patternsLoaded) populateCard();
    else patternsPromise.catch(() => {});
  }

  function restorePageFocus() {
    const focusedInsideCard = shadow?.activeElement;
    if (focusedInsideCard && typeof focusedInsideCard.blur === "function") focusedInsideCard.blur();
    if (previousFocus?.isConnected && typeof previousFocus.focus === "function") {
      try { previousFocus.focus({ preventScroll: true }); } catch { previousFocus.focus(); }
    } else if (document.body?.focus) {
      document.body.setAttribute("tabindex", "-1");
      document.body.focus({ preventScroll: true });
    }
  }

  function setCardVisible(visible) {
    if (cardHost) cardHost.style.display = visible ? "block" : "none";
  }

  function showStatus(message) {
    if (statusLine) {
      statusLine.textContent = message;
      statusLine.hidden = !message;
    }
  }

  function validateRepeatCount() {
    const value = Number(repeatInput?.value);
    return Number.isSafeInteger(value) && value >= 1 && value <= 1000000 ? value : null;
  }

  async function runPattern() {
    if (running || !cardHost || !patternsLoaded) return;
    const count = validateRepeatCount();
    if (!count) {
      repeatInput?.focus();
      return;
    }
    const patternId = patternSelect?.value;
    if (!patternId) return;
    selectedId = patternId;
    repeatValue = String(count);
    running = true;
    patternSelect.disabled = true;
    repeatInput.disabled = true;
    showStatus("");
    restorePageFocus();
    setCardVisible(false);

    try {
      await send({
        type: "RUN_PATTERN",
        patternId,
        count
      });
    } catch (error) {
      running = false;
      setCardVisible(true);
      patternSelect.disabled = false;
      repeatInput.disabled = false;
      showStatus(error.message || "No se pudo iniciar la secuencia.");
    }
  }

  function cancel() {
    if (running) {
      send({ type: "CANCEL_PATTERN" }).catch(() => {});
      return;
    }
    if (cardHost?.isConnected) cardHost.remove();
    cardHost = null;
    shadow = null;
    patternSelect = null;
    repeatInput = null;
    statusLine = null;
    previousFocus = null;
  }

  chrome.runtime.onMessage.addListener((message) => {
    if (message?.type !== "NATIVE_STATUS") return;
    running = false;
    if (!cardHost) buildCard();
    setCardVisible(true);
    if (patternSelect) patternSelect.disabled = false;
    if (repeatInput) repeatInput.disabled = false;

    if (message.status === "CANCELLED") showStatus("Secuencia cancelada.");
    else if (message.status === "FINISHED") showStatus("Secuencia finalizada.");
    else showStatus(message.message || "No se pudo ejecutar la secuencia.");
  });

  document.addEventListener("keydown", (event) => {
    const activation = event.code === "F10" && event.ctrlKey && event.shiftKey &&
      !event.altKey && !event.metaKey;
    if (activation) {
      event.preventDefault();
      event.stopImmediatePropagation();
      openCard();
      return;
    }

    if (event.key === "Escape" && (cardHost || running)) {
      event.preventDefault();
      event.stopImmediatePropagation();
      cancel();
      return;
    }

    if (event.key === "Enter" && cardHost && cardHost.style.display !== "none" && !running && patternsLoaded) {
      event.preventDefault();
      event.stopImmediatePropagation();
      runPattern();
    }
  }, true);
})();
