/* Kid lesson videos.
   - The part being learned: "Con xong phần này rồi" stays locked until the video stretch is watched to its end;
     seeking forward past the furthest point watched jumps back, and the speed stays at 1x. At the end the video
     pauses and the part is sent as done, so a question in the video opens by itself.
   - A part watched again: it only pauses at data-end (YouTube's end= would jump to the end of the whole video).
   If the YouTube API does not load, the button is unlocked again so the lesson never gets stuck. */
(function () {
  var frames = Array.prototype.slice.call(document.querySelectorAll("iframe[data-kid-video]"));
  if (!frames.length) return;

  var nextForm = document.getElementById("next-part");
  var nextButton = nextForm && nextForm.querySelector("button[type=submit]");
  var hint = document.getElementById("next-part-hint");
  var currentFrame = frames.filter(function (frame) { return frame.getAttribute("data-current") === "1"; })[0];

  function lock(locked) {
    if (!nextButton || !currentFrame) return;
    nextButton.disabled = locked;
    if (hint) hint.hidden = !locked;
  }
  lock(true);
  // No player after a while (blocked script, no network): fall back to the button by hand.
  var fallback = setTimeout(function () { lock(false); }, 10000);

  function watch(frame) {
    var current = frame === currentFrame;
    var start = Number(frame.getAttribute("data-start")) || 0;
    var end = Number(frame.getAttribute("data-end")) || 0;
    var furthest = start, timer = null, finished = false, player;

    function stopAt() {
      // A stretch ends at data-end; a whole video a moment before its real end.
      return end > 0 ? end - 0.25 : Math.max(0, player.getDuration() - 1);
    }

    function check() {
      if (finished || !player || !player.getCurrentTime) return;
      var at = player.getCurrentTime();
      if (current) {
        if (at > furthest + 2) { player.seekTo(furthest, true); return; } // no skipping ahead
        furthest = Math.max(furthest, at);
      }
      var stop = stopAt();
      if (!(stop > 0) || at < stop) return;
      finished = true;
      clearInterval(timer);
      player.pauseVideo();
      if (current && nextForm) { lock(false); nextForm.submit(); }
    }

    if (!current && !(end > 0)) return; // a whole video watched again: nothing to control

    player = new YT.Player(frame, {
      events: {
        onReady: function () { if (current) clearTimeout(fallback); },
        onPlaybackRateChange: function () { if (current && player.getPlaybackRate() !== 1) player.setPlaybackRate(1); },
        onStateChange: function (event) {
          clearInterval(timer);
          if (event.data === YT.PlayerState.PLAYING) {
            if (!current) finished = false; // watching again from the start is fine
            if (current && player.getPlaybackRate() !== 1) player.setPlaybackRate(1);
            timer = setInterval(check, 250);
          }
          check(); // also catches a seek made while paused, and the video ending
        }
      }
    });
  }

  var previous = window.onYouTubeIframeAPIReady;
  window.onYouTubeIframeAPIReady = function () {
    if (typeof previous === "function") previous();
    frames.forEach(watch);
  };

  var api = document.createElement("script");
  api.src = "https://www.youtube.com/iframe_api";
  api.async = true;
  api.onerror = function () { clearTimeout(fallback); lock(false); };
  document.head.appendChild(api);
})();
