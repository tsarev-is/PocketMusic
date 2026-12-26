// The menu button of narrow screens opens the navigation and tells assistive technology whether it is open.
(function () {
  var button = document.querySelector(".burger"), nav = document.getElementById("site-nav");
  function show(open) {
    nav.classList.toggle("open", open);
    button.setAttribute("aria-expanded", open);
  }
  button.addEventListener("click", function () { show(!nav.classList.contains("open")); });
  document.addEventListener("keydown", function (event) {
    if (event.key === "Escape" && nav.classList.contains("open")) {
      show(false);
      button.focus();
    }
  });
})();

// "Download" leads to the page with all files. Once a page is loaded, it takes the file for the system of the visitor instead.
// The wide button keeps its width when it gets the name of the system, so nothing moves.
addEventListener("load", function () {
  var agent = navigator.userAgent, word = document.documentElement.lang === "ru" ? " для " : " for ";
  var system = /Android/.test(agent) ? "Android" : /aarch64|armv|CrOS/.test(agent) ? "" : /Windows NT/.test(agent) ? "Windows" : /Linux/.test(agent) ? "Linux" : "";
  var files = {
    Linux: "https://github.com/tsarev-is/PocketMusic/releases/download/desktop-latest/PocketMusic-x86_64.AppImage",
    Windows: "https://github.com/tsarev-is/PocketMusic/releases/download/desktop-latest/PocketMusic-Setup-x64.exe"
  };
  function take(file) {
    document.querySelectorAll("[data-download]").forEach(function (button) {
      button.href = file;
      if (button.classList.contains("big")) button.textContent += word + system;
    });
  }
  if (files[system]) take(files[system]);
  // The name of the APK has its version, so GitHub is asked for it; without an answer the links stay as they are.
  var direct = document.querySelector("[data-apk]");
  if (system !== "Android" && !direct) return;
  fetch("https://api.github.com/repos/tsarev-is/PocketMusic/releases/latest")
    .then(function (answer) { return answer.json(); })
    .then(function (release) {
      var apk = release.assets.filter(function (asset) { return /\.apk$/i.test(asset.name); })[0].browser_download_url;
      if (direct) direct.href = apk;
      if (system === "Android") take(apk);
    })
    .catch(function () {});
});
