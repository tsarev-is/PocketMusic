// The download button takes the APK of the latest release straight from GitHub; without an answer it leads to the page of the release.
(function () {
  var ru = document.documentElement.lang === "ru";
  var buttons = document.querySelectorAll("[data-download]");
  var meta = document.querySelectorAll("[data-download-meta]");
  fetch("https://api.github.com/repos/tsarev-is/PocketMusic/releases/latest", { headers: { Accept: "application/vnd.github+json" } })
    .then(function (answer) { return answer.ok ? answer.json() : Promise.reject(answer.status); })
    .then(function (release) {
      var apk = (release.assets || []).filter(function (asset) { return /\.apk$/i.test(asset.name); })[0];
      if (!apk) return;
      buttons.forEach(function (button) { button.href = apk.browser_download_url; });
      var version = (release.tag_name || "").replace(/^v/, "");
      var size = Math.round(apk.size / 1048576);
      var day = new Date(release.published_at).toLocaleDateString(ru ? "ru-RU" : "en-GB", { day: "numeric", month: "long", year: "numeric" });
      var text = (ru ? "Версия " : "Version ") + version + " · " + size + (ru ? " МБ · " : " MB · ") + day;
      meta.forEach(function (line) { line.textContent = text; });
    })
    .catch(function () { /* The link to the page of the latest release stays. */ });
})();

// The menu button of narrow screens opens the navigation and tells assistive technology whether it is open.
(function () {
  var button = document.querySelector(".burger");
  var nav = document.getElementById("site-nav");
  if (!button || !nav) return;
  button.addEventListener("click", function () {
    var open = nav.classList.toggle("open");
    button.setAttribute("aria-expanded", open ? "true" : "false");
  });
  document.addEventListener("keydown", function (event) {
    if (event.key === "Escape" && nav.classList.contains("open")) {
      nav.classList.remove("open");
      button.setAttribute("aria-expanded", "false");
      button.focus();
    }
  });
})();
