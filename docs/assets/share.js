// The page of a shared track. The code behind «#» stays in this browser: it names the source of the track and what finds it there.
// y and Y: a video of YouTube Music or YouTube; s and S: a track of SoundCloud by its number or its page; b: a track of Bandcamp;
// f: a file of a phone with Pocket Music, shared over Soulseek (its fields, deflated, in base64url).
// A code of a page may end with «~» and the title and the artist of the track, one per line, deflated, in base64url.
(function () {
  var ru = (navigator.language || "").toLowerCase().indexOf("ru") === 0;
  var words = ru ? {
    title: "Трек в Pocket Music",
    open: "Открыть в Pocket Music",
    get: "Скачать Pocket Music",
    youtubeMusic: "Слушать в YouTube Music",
    youtube: "Смотреть на YouTube",
    soundcloud: "Слушать на SoundCloud",
    bandcamp: "Слушать на Bandcamp",
    pageNote: "Название трека в сообщении над ссылкой. Если Pocket Music уже стоит, нажмите «Открыть в Pocket Music».",
    namedNote: "Если Pocket Music уже стоит, нажмите «Открыть в Pocket Music»: там откроется карточка трека.",
    fileNote: "Этот трек лежит на телефоне того, кто прислал ссылку. Скачать его можно в Pocket Music, пока у него открыто приложение и есть Wi-Fi.",
    broken: "Ссылка повреждена: попросите прислать её ещё раз."
  } : {
    title: "A track in Pocket Music",
    open: "Open in Pocket Music",
    get: "Get Pocket Music",
    youtubeMusic: "Listen on YouTube Music",
    youtube: "Watch on YouTube",
    soundcloud: "Listen on SoundCloud",
    bandcamp: "Listen on Bandcamp",
    pageNote: "The name of the track is in the message above the link. If Pocket Music is installed, press «Open in Pocket Music».",
    namedNote: "If Pocket Music is installed, press «Open in Pocket Music» to see the card of the track there.",
    fileNote: "This track is on the phone of whoever sent the link. Pocket Music can download it while their app is open and on Wi-Fi.",
    broken: "The link is damaged: ask for it once more."
  };
  if (!ru) {
    document.documentElement.lang = "en";
    document.querySelector("[data-home]").href = "/PocketMusic/en/";
    document.querySelector("[data-get]").href = "/PocketMusic/en/#download";
  }

  var $ = function (name) { return document.querySelector("[data-" + name + "]"); };
  $("get").textContent = words.get;
  // Each code shown counts; a decode that ends after another code came in is dropped.
  var shown = 0;
  render();
  window.addEventListener("hashchange", render);

  function render() {
    var current = ++shown;
    show(words.title, "");
    $("open").hidden = true;
    $("source").hidden = true;

    // A messenger may take the full stop after the link into it: no code ends with one.
    var code = (location.hash.slice(1) || new URLSearchParams(location.search).get("c") || "").replace(/\.+$/, "");
    if (!/^[A-Za-z0-9_.\/~-]{2,4000}$/.test(code)) {
      $("note").textContent = words.broken;
      return;
    }

    // The intent carries the whole code, the names too: the app draws the card of the track from them.
    var tilde = code.indexOf("~");
    var names = tilde < 0 ? null : code.slice(tilde + 1);
    var head = tilde < 0 ? code : code.slice(0, tilde);
    var kind = head[0], rest = head.slice(1), source = null, label = null, match;
    if ((kind === "y" || kind === "Y") && /^[A-Za-z0-9_-]{11}$/.test(rest)) {
      source = (kind === "y" ? "https://music.youtube.com/watch?v=" : "https://www.youtube.com/watch?v=") + rest;
      label = kind === "y" ? words.youtubeMusic : words.youtube;
    } else if (kind === "s" && /^[0-9]{1,20}$/.test(rest)) {
      source = "https://w.soundcloud.com/player/?url=" + encodeURIComponent("https://api.soundcloud.com/tracks/" + rest);
      label = words.soundcloud;
    } else if (kind === "S" && /^[A-Za-z0-9_-]{1,100}\/[A-Za-z0-9_-]{1,200}$/.test(rest)) {
      source = "https://soundcloud.com/" + rest;
      label = words.soundcloud;
    } else if (kind === "b" && (match = /^([a-z0-9-]{1,63})\/([A-Za-z0-9_-]{1,200})((?:\.[0-9]{1,20}){2,3})?$/.exec(rest))) {
      source = "https://" + match[1] + ".bandcamp.com/track/" + match[2];
      label = words.bandcamp;
    } else if (!(kind === "f" && names === null && /^[A-Za-z0-9_-]+$/.test(rest))) {
      $("note").textContent = words.broken;
      return;
    }

    // Android hands the link to Pocket Music when it is installed; otherwise the browser comes back to «Скачать».
    if (/android/i.test(navigator.userAgent)) {
      var open = $("open");
      open.textContent = words.open;
      open.href = "intent://tsarev-is.github.io/PocketMusic/t/?c=" + code + "#Intent;scheme=https;package=com.pocketmusic;S.browser_fallback_url=" +
        encodeURIComponent(location.origin + (ru ? "/PocketMusic/#download" : "/PocketMusic/en/#download")) + ";end";
      open.hidden = false;
    }

    if (kind === "f") {
      $("note").textContent = words.fileNote;
      showFile(rest, current);
      return;
    }

    var link = $("source");
    link.href = source;
    link.textContent = label;
    link.hidden = false;
    $("note").textContent = words.pageNote;
    if (names !== null) showNames(names, current);
  }

  // The title and the artist of a page, one per line; the artist may be empty.
  function showNames(packed, current) {
    inflate(packed, function (text) {
      var fields = text.split("\n");
      if (current !== shown || fields.length !== 2 || !fields[0]) return;
      show(fields[0], fields[1]);
      $("note").textContent = words.namedNote;
    });
  }

  // The fields of the file, one per line: user, path, size, title, artist, album, length.
  function showFile(packed, current) {
    inflate(packed, function (text) {
      var fields = text.split("\n");
      if (current !== shown || fields.length !== 7) return;
      show(fields[3], [fields[4], fields[5]].filter(Boolean).join(" · "));
    });
  }

  function show(title, artist) {
    $("title").textContent = title;
    $("artist").textContent = artist;
    document.title = title === words.title ? title : title + " · Pocket Music";
  }

  // Base64url of raw deflate back to the text; a damaged or too long one leaves the heading general.
  function inflate(packed, then) {
    if (typeof DecompressionStream === "undefined" || !/^[A-Za-z0-9_-]{1,4000}$/.test(packed)) return;
    var base64 = packed.replace(/-/g, "+").replace(/_/g, "/");
    while (base64.length % 4) base64 += "=";
    var bytes;
    try {
      bytes = Uint8Array.from(atob(base64), function (c) { return c.charCodeAt(0); });
    } catch (e) {
      return;
    }
    var stream = new Blob([bytes]).stream().pipeThrough(new DecompressionStream("deflate-raw"));
    new Response(stream).text().then(function (text) {
      if (text.length <= 8192) then(text);
    }).catch(function () { /* The heading stays general. */ });
  }
})();
