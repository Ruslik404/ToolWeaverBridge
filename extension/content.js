let isBridgeActive = false;
let isWaitingForServer = false;
let debounceTimer = null;
const processedSignatures = new Set();

function getMessageSignature(text) {
  return `${text.length}:${text.slice(0, 80)}:${text.slice(-80)}`;
}

function getAssistantMessages() {
  const dsBlocks = document.querySelectorAll(".ds-markdown");
  if (dsBlocks.length > 0) return Array.from(dsBlocks);

  const mdBlocks = document.querySelectorAll(".qwen-markdown, .response-message-content, .markdown-body");
  if (mdBlocks.length > 0) return Array.from(mdBlocks);

  const textNodes = document.querySelectorAll(".qwen-markdown-text-node");
  if (textNodes.length > 0) {
    const lastNode = textNodes[textNodes.length - 1];
    const container = lastNode.closest("[class*='message'], [class*='response'], [class*='chat']") || lastNode.parentElement;
    return container ? [container] : [];
  }
  return [];
}

function isAiGenerating() {
  const stopBtn = document.querySelector(
    "button[aria-label*='Stop'], button[aria-label*='Остановить'], [class*='stop-button'], [class*='stopButton']"
  );
  return stopBtn !== null && stopBtn.offsetParent !== null;
}

function autoClickContinueIfPaused() {
  const buttons = document.querySelectorAll("button, div[role='button']");
  for (const btn of buttons) {
    const label = (btn.innerText || btn.textContent || "").trim();
    if (/^(Continue|Продолжить|Continue generating)$/i.test(label) && btn.offsetParent !== null) {
      console.log("[ToolWeaver] Пауза генерации — нажимаю Continue...");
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
      getAssistantMessages().forEach(el => {
        const txt = extractCleanMessageText(el);
        if (txt) processedSignatures.add(getMessageSignature(txt));
      });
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

function attachVirtualFile(fileName, fileContent) {
  const fileInput = document.querySelector("input[type='file']");
  if (!fileInput) return false;

  const file = new File([fileContent], fileName, { type: "text/plain;charset=utf-8" });
  const dt = new DataTransfer();
  dt.items.add(file);
  fileInput.files = dt.files;
  fileInput.dispatchEvent(new Event("change", { bubbles: true }));
  return true;
}

function sendReplyToChat(replyText, attachmentName = null, attachmentContent = null) {
  const textarea = document.querySelector("textarea");
  if (!textarea) return;

  let attached = false;
  if (attachmentName && attachmentContent) {
    attached = attachVirtualFile(attachmentName, attachmentContent);
  }

  textarea.focus();
  const nativeSetter = Object.getOwnPropertyDescriptor(window.HTMLTextAreaElement.prototype, "value").set;
  nativeSetter.call(textarea, replyText);

  textarea.dispatchEvent(new Event("input", { bubbles: true }));
  textarea.dispatchEvent(new Event("change", { bubbles: true }));
  textarea.dispatchEvent(new CompositionEvent("compositionend", { bubbles: true, data: replyText }));

  const humanDelay = (attached ? 2000 : 2500) + Math.floor(Math.random() * 1500);
  setTimeout(() => {
    const qwenSendBtn = document.querySelector("button.send-button:not(.disabled)");

    if (textarea && textarea.value && textarea.value.trim()) {
      textarea.dispatchEvent(new KeyboardEvent("keydown", {
        key: "Enter", code: "Enter", keyCode: 13, which: 13,
        bubbles: true, cancelable: true
      }));
    }

    if (qwenSendBtn && !document.querySelector(".ds-markdown")) {
      qwenSendBtn.click();
    }
  }, humanDelay);
}

function hasIncompleteCodeBlock(text) {
  const openCount = (text.match(/\[\[CODE\]\]/gi) || []).length;
  const closeCount = (text.match(/\[\[\/CODE\]\]/gi) || []).length;
  return openCount > closeCount;
}

async function checkAndProcessMessage() {
  if (!isBridgeActive || isWaitingForServer || isAiGenerating()) return;
  if (autoClickContinueIfPaused()) return;

  const messages = getAssistantMessages();
  if (messages.length === 0) return;

  const lastMessage = messages[messages.length - 1];

  let targetContainer = lastMessage;
  const parentTurn = lastMessage.closest("[class*='message'], [class*='assistant'], [class*='response']");
  if (parentTurn) {
    const turnBlocks = Array.from(parentTurn.querySelectorAll(".ds-markdown, .qwen-markdown, .response-message-content, .markdown-body"));
    if (turnBlocks.length > 1) {
      targetContainer = parentTurn;
    }
  }

  const text = extractCleanMessageText(targetContainer);
  if (!text) return;

  if (hasIncompleteCodeBlock(text) && !lastMessage.dataset.twWaitedCode) {
    lastMessage.dataset.twWaitedCode = "true";
    scheduleCheck(1000);
    return;
  }

  await new Promise(r => setTimeout(r, 450));
  if (isAiGenerating()) return;

  const stableText = extractCleanMessageText(targetContainer);
  if (stableText !== text) {
    scheduleCheck(600);
    return;
  }

  const sig = getMessageSignature(stableText);
  if (processedSignatures.has(sig)) {
    return;
  }

  processedSignatures.add(sig);
  isWaitingForServer = true;

  try {
    const response = await fetch("http://localhost:5155/execute", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ aiResponse: stableText })
    });

    const data = await response.json();
    if (data.hasToolCall && data.systemReply) {
      sendReplyToChat(data.systemReply, data.attachmentName, data.attachmentContent);
    }
  } catch (err) {
    console.error("[ToolWeaver] Ошибка связи с сервером:", err);
  } finally {
    isWaitingForServer = false;
  }
}

function extractCleanMessageText(el) {
  const clone = el.cloneNode(true);
  clone.querySelectorAll(
    "[class*='line-number'], [class*='linenumber'], .gutter, button, [class*='copy'], [class*='header']"
  ).forEach(node => node.remove());

  clone.querySelectorAll("pre").forEach(pre => {
    const wrapper = pre.closest("[class*='code-block'], [class*='codeBlock'], [class*='code_block']");
    if (wrapper && wrapper !== clone && !wrapper.querySelector("pre + pre")) {
      wrapper.replaceWith(pre);
    } else if (pre.parentElement && pre.parentElement !== clone && pre.parentElement.children.length === 2) {
      const sibling = Array.from(pre.parentElement.children).find(ch => ch !== pre);
      if (sibling && /copy|download|копировать|скачать/i.test(sibling.innerText || sibling.textContent || "")) {
        sibling.remove();
      }
    }
  });

  clone.querySelectorAll("h1, h2, h3, h4, h5, h6").forEach(h => {
    if (!h.closest("pre, code")) {
      const level = parseInt(h.tagName[1], 10);
      h.prepend(document.createTextNode("#".repeat(level) + " "));
    }
  });
  clone.querySelectorAll("li").forEach(li => {
    if (!li.closest("pre, code")) {
      li.prepend(document.createTextNode("- "));
    }
  });
  clone.querySelectorAll("strong, b").forEach(b => {
    if (!b.closest("pre, code")) {
      b.prepend(document.createTextNode("**"));
      b.append(document.createTextNode("**"));
    }
  });

  const sandbox = document.createElement("div");
  sandbox.style.cssText = "position:fixed; left:-99999px; top:0; white-space:pre-wrap;";
  sandbox.appendChild(clone);
  document.body.appendChild(sandbox);
  const result = sandbox.innerText.trim();
  document.body.removeChild(sandbox);
  return result;
}

function scheduleCheck(delay = 1000) {
  clearTimeout(debounceTimer);
  debounceTimer = setTimeout(checkAndProcessMessage, delay);
}

const observer = new MutationObserver(() => {
  if (!isBridgeActive) return;
  scheduleCheck(1000);
});

observer.observe(document.body, { childList: true, subtree: true, characterData: true });
setTimeout(createControlPanel, 1500);
