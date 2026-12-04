/* Lesson editor, "Câu hỏi giữa video": a YouTube player whose current time fills the time box,
   and the m:ss chips that seek the player near a placed question. Without the player the time is typed by hand. */
(function () {
  var host = document.getElementById("vc-player");
  if (!host) return;
  var player = null;
  var nowButton = document.getElementById("vc-now");
  var timeBox = document.getElementById("vc-time");

  function format(total) {
    total = Math.max(0, Math.floor(total));
    var h = Math.floor(total / 3600), m = Math.floor(total / 60) % 60, s = total % 60;
    var pad = function (n) { return (n < 10 ? "0" : "") + n; };
    return h > 0 ? h + ":" + pad(m) + ":" + pad(s) : m + ":" + pad(s);
  }

  window.onYouTubeIframeAPIReady = function () {
    player = new YT.Player("vc-player", {
      host: "https://www.youtube-nocookie.com",
      videoId: host.getAttribute("data-video"),
      playerVars: { rel: 0, modestbranding: 1, playsinline: 1 },
      events: {
        onReady: function () { if (nowButton) nowButton.hidden = false; }
      }
    });
  };

  if (nowButton && timeBox) {
    nowButton.addEventListener("click", function () {
      if (!player || !player.getCurrentTime) return;
      var at = player.getCurrentTime();
      if (at < 1) { timeBox.value = ""; timeBox.placeholder = "Hãy phát video trước"; timeBox.focus(); return; }
      player.pauseVideo();
      timeBox.value = format(at);
      timeBox.focus();
    });
  }

  document.querySelectorAll("[data-seek]").forEach(function (chip) {
    chip.addEventListener("click", function () {
      if (!player || !player.seekTo) return;
      // Start a few seconds before the moment, so the question is seen in context.
      player.seekTo(Math.max(0, Number(chip.getAttribute("data-seek")) - 5), true);
      player.playVideo();
      host.scrollIntoView({ behavior: "smooth", block: "center" });
    });
  });

  var api = document.createElement("script");
  api.src = "https://www.youtube.com/iframe_api";
  api.async = true;
  document.head.appendChild(api);
})();
