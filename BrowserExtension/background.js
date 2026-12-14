// FocusTracker: повідомляє програмі на ПК (ws://localhost:47615/ws) адресу й назву активної вкладки.
// Програма рахує час по сайтах і, коли ліміт чи фокус-режим забороняє сайт, просить закрити вкладку.
// Нічого не надсилається в інтернет: лише локальній програмі на цьому комп'ютері.

const ENDPOINT = "ws://localhost:47615/ws";
const KEEPALIVE_MS = 20000; // повідомлення частіше ніж раз на 30 с не дають браузеру приспати фон

let socket = null;
let keepalive = null;

function connected() {
  return socket !== null && socket.readyState === WebSocket.OPEN;
}

function connect() {
  if (socket !== null && (socket.readyState === WebSocket.OPEN || socket.readyState === WebSocket.CONNECTING)) return;
  let ws;
  try {
    ws = new WebSocket(ENDPOINT);
  } catch (e) {
    return;
  }
  socket = ws;
  ws.onopen = () => {
    report();
    clearInterval(keepalive);
    keepalive = setInterval(() => (connected() ? report() : clearInterval(keepalive)), KEEPALIVE_MS);
  };
  ws.onmessage = (event) => {
    let message;
    try { message = JSON.parse(event.data); } catch (e) { return; }
    if (message.type === "close" && Number.isInteger(message.tabId)) closeTab(message.tabId);
  };
  ws.onclose = () => {
    if (socket === ws) socket = null;
    clearInterval(keepalive);
  };
  ws.onerror = () => {}; // програма не запущена — спробуємо пізніше
}

async function report() {
  if (!connected()) { connect(); return; }
  let tab;
  try {
    [tab] = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
  } catch (e) {
    return;
  }
  if (!tab || !connected()) return;
  socket.send(JSON.stringify({
    type: "tab",
    tabId: tab.id,
    url: tab.url || tab.pendingUrl || "",
    title: tab.title || "",
    favIconUrl: tab.favIconUrl || "",
  }));
}

// Закриваємо лише ту вкладку; якщо вона остання у вікні — відкриваємо нову порожню, щоб не закрити вікно
async function closeTab(tabId) {
  try {
    const tab = await chrome.tabs.get(tabId);
    const tabs = await chrome.tabs.query({ windowId: tab.windowId });
    if (tabs.length <= 1) {
      await chrome.tabs.update(tabId, { url: "chrome://newtab/" });
    } else {
      await chrome.tabs.remove(tabId);
    }
  } catch (e) {
    // вкладку вже закрили
  }
}

chrome.tabs.onActivated.addListener(report);
chrome.tabs.onUpdated.addListener((tabId, change, tab) => {
  if (tab.active && (change.url || change.title || change.favIconUrl || change.status === "complete")) report();
});
chrome.windows.onFocusChanged.addListener(report);

// Перепідключення, якщо програму запустили пізніше за браузер
chrome.alarms.create("reconnect", { periodInMinutes: 0.5 });
chrome.alarms.onAlarm.addListener(() => connect());
chrome.runtime.onStartup.addListener(connect);
chrome.runtime.onInstalled.addListener(connect);

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (message === "status") sendResponse({ connected: connected() });
});

connect();
