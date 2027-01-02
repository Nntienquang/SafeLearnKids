/* Kid lesson videos.
   - The part being learned: "Con xong phần này rồi" stays locked until the video stretch is watched to its end;
     seeking forward past the furthest point watched jumps back, and the speed stays at 1x. At the end the video
     pauses and the part is sent as done, so a question in the video opens by itself.
   - A part watched again: it only pauses at data-end (YouTube's end= would jump to the end of the whole video).
   If the YouTube API does not load, or the video cannot play (private, removed, not embeddable), the button is
   unlocked again so the lesson never gets stuck. A slow network only unlocks it after a long wait (BUG-026). */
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
  // No player after a while (blocked script, no network): fall back to the button by hand. While the API has loaded
  // and the player is still getting ready, it waits longer, so a slow connection does not let the video be skipped.
  var created = false, fallback = setTimeout(function giveUp() {
    if (created && !giveUp.waited) { giveUp.waited = true; fallback = setTimeout(giveUp, 20000); return; }
    lock(false);
  }, 10000);

  function watch(frame) {
    var current = frame === currentFrame;
    var start = Number(frame.getAttribute("data-start")) || 0;
    var end = Number(frame.getAttribute("data-end")) || 0;
    var furthest = start, timer = null, finished = false, player, lastTick = 0;

    function stopAt() {
      // A stretch ends at data-end; a whole video a moment before its real end. A data-end past the real end (a video
      // shortened on YouTube) stops at the real end instead.
      var duration = player.getDuration ? player.getDuration() : 0;
      var whole = duration > 1 ? duration - 1 : duration;
      if (end > 0) return duration > 0 ? Math.min(end - 0.25, whole) : end - 0.25;
      return Math.max(0, whole);
    }

    function done() {
      if (finished) return;
      finished = true;
      clearInterval(timer);
      if (player.pauseVideo) player.pauseVideo();
      if (current && nextForm) { lock(false); nextForm.submit(); }
    }

    function check() {
      if (finished || !player || !player.getCurrentTime) return;
      var at = player.getCurrentTime(), now = Date.now();
      if (current) {
        // A background tab or a slow phone runs this timer late: the time that really passed is allowed, only a jump
        // beyond it counts as skipping ahead.
        var allowed = 2 + (lastTick ? Math.max(0, (now - lastTick) / 1000) : 0);
        lastTick = now;
        if (at > furthest + allowed) { player.seekTo(furthest, true); return; } // no skipping ahead
        furthest = Math.max(furthest, at);
      }
      var stop = stopAt();
      if (!(stop > 0) || at < stop) return;
      done();
    }

    if (!current && !(end > 0)) return; // a whole video watched again: nothing to control

    if (current) created = true;
    player = new YT.Player(frame, {
      events: {
        onReady: function () { if (current) clearTimeout(fallback); },
        // The video cannot play here: the part is not held hostage by it.
        onError: function () { if (current) { clearTimeout(fallback); clearInterval(timer); lock(false); } },
        onPlaybackRateChange: function () { if (current && player.getPlaybackRate() !== 1) player.setPlaybackRate(1); },
        onStateChange: function (event) {
          clearInterval(timer);
          lastTick = 0;
          if (event.data === YT.PlayerState.PLAYING) {
            if (!current) finished = false; // watching again from the start is fine
            if (current && player.getPlaybackRate() !== 1) player.setPlaybackRate(1);
            lastTick = Date.now();
            timer = setInterval(check, 250);
          }
          // The video played to its real end (a very short one, or data-end past its length): the stretch is done.
          if (event.data === YT.PlayerState.ENDED && (current ? furthest + 3 >= stopAt() || player.getDuration() <= 3 : end > 0)) { done(); return; }
          check(); // also catches a seek made while paused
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
