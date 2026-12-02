let isBridgeActive = false;
let isWaitingForServer = false;
let debounceTimer = null;

function getAssistantMessages() {
  const dsBlocks = document.querySelectorAll(".ds-markdown");
  if (dsBlocks.length > 0) return dsBlocks;

  const mdBlocks = document.querySelectorAll(".qwen-markdown, .response-message-content, .markdown-body");
  if (mdBlocks.length > 0) return mdBlocks;

  const textNodes = document.querySelectorAll(".qwen-markdown-text-node");
  if (textNodes.length > 0) {
    const lastNode = textNodes[textNodes.length - 1];
    const container = lastNode.closest("[class*='message'], [class*='response'], [class*='chat']") || lastNode.parentElement;
    return container ? [container] : [];
  }
  return [];
}

function isAiGenerating() {
  return (
    document.querySelector("[class*='stop']") !== null ||
    document.querySelector("button[aria-label*='Stop']") !== null ||
    document.querySelector("button[aria-label*='Остановить']") !== null ||
    document.querySelector(".ds-icon-button--disabled") !== null
  );
}

// Автокликер по кнопке Continue / Продолжить, если модель упёрлась в лимит длины ответа
function autoClickContinueIfPaused() {
  const buttons = document.querySelectorAll("button, div[role='button']");
  for (const btn of buttons) {
    const label = (btn.innerText || btn.textContent || "").trim();
    if (/^(Continue|Продолжить|Continue generating)$/i.test(label) && btn.offsetParent !== null) {
      console.log("[ToolWeaver] Обнаружена пауза генерации — нажимаю Continue...");
      btn.click();
      return true;
    }
  }
  return false;
}

function createControlPanel() {
  if (document.getElementById("tw-bridge-panel")) return;
  const panel = document.createElement("div");
  panel.id = "tw-bridge-panel";
  panel.style.cssText = `
    position: fixed; top: 12px; right: 220px; z-index: 99999;
    display: flex; gap: 8px; background: #1e1e2e; padding: 6px 10px;
    border-radius: 8px; border: 1px solid #45475a; font-family: monospace;
    font-size: 12px; color: #cdd6f4; box-shadow: 0 4px 12px rgba(0,0,0,0.3);
  `;

  const toggleBtn = document.createElement("button");
  toggleBtn.textContent = "Bridge: OFF";
  toggleBtn.style.cssText = "cursor:pointer; background:#f38ba8; color:#11111b; border:none; padding:4px 8px; border-radius:4px; font-weight:bold;";

  toggleBtn.onclick = () => {
    isBridgeActive = !isBridgeActive;
    toggleBtn.textContent = isBridgeActive ? "Bridge: ON" : "Bridge: OFF";
    toggleBtn.style.background = isBridgeActive ? "#a6e3a1" : "#f38ba8";

    if (isBridgeActive) {
      getAssistantMessages().forEach(el => el.setAttribute("data-tw-processed", "true"));
    }
  };

  const promptBtn = document.createElement("button");
  promptBtn.textContent = "Copy Prompt";
  promptBtn.style.cssText = "cursor:pointer; background:#89b4fa; color:#11111b; border:none; padding:4px 8px; border-radius:4px; font-weight:bold;";

  promptBtn.onclick = async () => {
    try {
      const res = await fetch("http://localhost:5155/prompt");
      const text = await res.text();
      await navigator.clipboard.writeText(text);
      promptBtn.textContent = "Copied!";
      setTimeout(() => (promptBtn.textContent = "Copy Prompt"), 1500);
    } catch {
      alert("Не удалось подключиться к localhost:5155. Убедись, что запущен сервер!");
    }
  };

  panel.appendChild(toggleBtn);
  panel.appendChild(promptBtn);
  document.body.appendChild(panel);
}

function sendReplyToChat(replyText) {
  const textarea = document.querySelector("textarea");
  if (!textarea) return;

  textarea.focus();
  const nativeSetter = Object.getOwnPropertyDescriptor(window.HTMLTextAreaElement.prototype, "value").set;
  nativeSetter.call(textarea, replyText);
  textarea.dispatchEvent(new Event("input", { bubbles: true }));

  setTimeout(() => {
    textarea.dispatchEvent(new KeyboardEvent("keydown", {
      key: "Enter", code: "Enter", keyCode: 13, which: 13, bubbles: true
    }));
  }, 300);
}

async function checkAndProcessMessage() {
  if (!isBridgeActive || isWaitingForServer || isAiGenerating()) return;

  // Если генерация остановилась на кнопке Continue — жмём её и ждём продолжения
  if (autoClickContinueIfPaused()) return;

  const messages = getAssistantMessages();
  if (messages.length === 0) return;

  const lastMessage = messages[messages.length - 1];
  if (lastMessage.getAttribute("data-tw-processed") === "true") return;

  const text = lastMessage.innerText.trim();
  if (!text) return;

  lastMessage.setAttribute("data-tw-processed", "true");
  isWaitingForServer = true;

  try {
    const response = await fetch("http://localhost:5155/execute", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ aiResponse: text })
    });

    const data = await response.json();
    if (data.hasToolCall && data.systemReply) {
      sendReplyToChat(data.systemReply);
    }
  } catch (err) {
    console.error("[ToolWeaver] Ошибка связи с сервером:", err);
  } finally {
    isWaitingForServer = false;
  }
}

const observer = new MutationObserver(() => {
  if (!isBridgeActive) return;
  clearTimeout(debounceTimer);
  debounceTimer = setTimeout(checkAndProcessMessage, 1200);
});

observer.observe(document.body, { childList: true, subtree: true, characterData: true });
setTimeout(createControlPanel, 1500);
