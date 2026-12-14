chrome.runtime.sendMessage("status", (response) => {
  const status = document.getElementById("status");
  const hint = document.getElementById("hint");
  if (response && response.connected) {
    status.textContent = "Підключено до програми";
    status.className = "ok";
    hint.textContent = "Час на сайтах рахується за адресою вкладки.";
  } else {
    status.textContent = "Програму не знайдено";
    status.className = "bad";
    hint.textContent = "Запустіть FocusTracker на цьому комп'ютері — розширення підключиться саме протягом 30 секунд.";
  }
});
