/* Lesson editor, "Câu hỏi giữa video": a YouTube player whose current time fills the time box,
   and the m:ss chips that seek the player near a placed question. Without the player the time is typed by hand. */
(function () {
  var host = document.getElementById("vc-player");
  if (!host) return;
  var player = null;
  var nowButton = document.getElementById("vc-now");
  var timeBox = document.getElementById("vc-time");
  var ready = false, pendingSeek = null;
  // A short spoken/visible note beside the time box, instead of only changing the placeholder (BUG-087).
  function say(text) {
    var note = document.getElementById("vc-note");
    if (!note && timeBox) { note = document.createElement("p"); note.id = "vc-note"; note.className = "hint"; note.setAttribute("role", "status"); timeBox.insertAdjacentElement("afterend", note); }
    if (note) note.textContent = text;
  }

  function format(total) {
    total = Math.max(0, Math.floor(total));
    var h = Math.floor(total / 3600), m = Math.floor(total / 60) % 60, s = total % 60;
    var pad = function (n) { return (n < 10 ? "0" : "") + n; };
    return h > 0 ? h + ":" + pad(m) + ":" + pad(s) : m + ":" + pad(s);
  }

  // Another script on the page (the lesson player) may also wait for the API: keep its callback too (BUG-055).
  var earlier = window.onYouTubeIframeAPIReady;
  window.onYouTubeIframeAPIReady = function () {
    if (typeof earlier === "function") { try { earlier(); } catch (e) { } }
    player = new YT.Player("vc-player", {
      host: "https://www.youtube-nocookie.com",
      videoId: host.getAttribute("data-video"),
      playerVars: { rel: 0, modestbranding: 1, playsinline: 1 },
      events: {
        onReady: function () {
          ready = true;
          if (nowButton) nowButton.hidden = false;
          if (pendingSeek != null) { var at = pendingSeek; pendingSeek = null; seek(at); }
        }
      }
    });
  };

  if (nowButton && timeBox) {
    nowButton.addEventListener("click", function () {
      if (!player || !player.getCurrentTime) return;
      var at = player.getCurrentTime();
      if (at < 1) { timeBox.value = ""; timeBox.placeholder = "Hãy phát video trước"; say("Hãy phát video tới đúng chỗ rồi bấm lại."); timeBox.focus(); return; }
      say("");
      player.pauseVideo();
      timeBox.value = format(at);
      timeBox.focus();
    });
  }

  function seek(at) {
    // Start a few seconds before the moment, so the question is seen in context.
    player.seekTo(Math.max(0, at - 5), true);
    player.playVideo();
    host.scrollIntoView({ behavior: "smooth", block: "center" });
  }

  document.querySelectorAll("[data-seek]").forEach(function (chip) {
    chip.addEventListener("click", function () {
      var at = Number(chip.getAttribute("data-seek"));
      // Clicked before YouTube is ready: remember it and jump once the player loads.
      if (!ready || !player || !player.seekTo) { pendingSeek = at; say("Video đang tải, sẽ tua tới câu hỏi ngay khi sẵn sàng."); return; }
      seek(at);
    });
  });

  var api = document.createElement("script");
  api.src = "https://www.youtube.com/iframe_api";
  api.async = true;
  api.onerror = function () { say("Không tải được trình phát YouTube. Hãy nhập thời điểm bằng tay (ví dụ 1:30)."); };
  document.head.appendChild(api);
})();
