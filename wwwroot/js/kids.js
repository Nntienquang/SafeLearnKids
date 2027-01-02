/* SafeLearn Kids · kids area (Areas/Kids) */
(function(){
'use strict';
var S=KL,UI=window.UI,$=UI.$,$$=UI.$$,esc=S.esc;
function kc(){return S.child(S.get().kidsChild);}
function main(html){var m=$('main');m.innerHTML=html;return m;}
function kind(k){return k==='Video'?'play':k==='Quiz'?'pen':'book';}
function href(l){return '/'+(l.kind==='Quiz'?'kids-quiz':l.kind==='Bài đọc'?'kids-reading':'kids-lesson')+'?id='+l.id;}
function thumb(c,ic,w,h){return '<div style="width:'+w+'px;height:'+h+'px;flex:0 0 auto;border-radius:18px;background:linear-gradient(135deg,'+c[0]+','+c[1]+');display:flex;align-items:center;justify-content:center;color:#fff"><i class="ic ic-'+ic+'"></i></div>';}
function subjStat(c,sj){var ls=S.LESSONS.filter(function(l){return l.subj===sj;});return {d:ls.filter(function(l){return S.prog(c.id,l.id).done;}).length,t:ls.length};}
/* Minutes left come from the server; the local store is only a fallback for the demo pages. */
/* Which child this page was made for: the server refuses it once another tab switched to another child (FIX-15). */
function kidQuery(){return window.SL_KID?'?kid='+encodeURIComponent(window.SL_KID):'';}
/* The page also closes when the child may no longer learn here: consent withdrawn (401), or the account signed out or
   locked, which the server answers by sending the request on to another page (QA-19). */
function beat(r){
  var to=r.status===409?'/kids-home':r.status===401?'/kids-picker':r.redirected?r.url:'';
  if(to){location.href=to;return null;}
  return r.ok&&/json/.test(r.headers.get('content-type')||'')?r.json():null;
}
function left(){var c=kc();return window.SL_KID_LEFT!=null?window.SL_KID_LEFT:c?S.remaining(c):0;}
function paintTop(){if($('.k-top[data-server]')){/* name is server-rendered; keep the live minutes from the heartbeat */var t=$('.k-top .k-pill.y');if(t&&window.SL_KID_LEFT!=null)t.innerHTML='<i class="ic ic-clock"></i>Còn '+window.SL_KID_LEFT+' phút';return;}var c=kc();if(!c)return;var y=$('.k-top .k-pill.y');if(y)y.innerHTML='<i class="ic ic-clock"></i>Còn '+left()+' phút';
  var p=$('.k-top .k-pill.p');if(p)p.innerHTML='<span class="av av-s" style="background:linear-gradient(135deg,'+c.c[0]+','+c.c[1]+')">'+esc(c.init)+'</span>'+esc(c.name);}
document.addEventListener('kl:ui',function(){
var P=UI.PAGE,q=new URLSearchParams(location.search);
if(P!=='kids-picker')paintTop();
document.addEventListener('kl:change',function(){if(P!=='kids-picker')paintTop();});
var exitLink=$$('a[href="/kids-picker"]');

/* ---------- read aloud: the device's own Vietnamese voice (Web Speech API); nothing is sent to a server ----------
   Buttons stay hidden unless a Vietnamese voice exists, so an English voice never mangles the text. A second press stops. */
var ttsButtons=$$('[data-tts]');
if(ttsButtons.length&&'speechSynthesis' in window&&'SpeechSynthesisUtterance' in window){
  var synth=window.speechSynthesis,viVoice=null,speaking=null;
  var pickVoice=function(){var vs=synth.getVoices();viVoice=vs.filter(function(v){return /^vi(-|_|$)/i.test(v.lang);})[0]||null;
    ttsButtons.forEach(function(b){b.hidden=!viVoice;});};
  var reset=function(){if(speaking){speaking.setAttribute('aria-pressed','false');speaking=null;}};
  pickVoice();
  if(synth.addEventListener)synth.addEventListener('voiceschanged',pickVoice);else synth.onvoiceschanged=pickVoice;
  ttsButtons.forEach(function(b){b.addEventListener('click',function(){
    var again=speaking===b;synth.cancel();reset();if(again||!viVoice)return;
    /* Each answer is read as its own phrase, not glued to the next one (BUG-055). */
    var text=b.dataset.tts.split(',').map(function(sel){var el=$(sel.trim());if(!el)return '';
      var opts=el.querySelectorAll('label');var raw=opts.length?Array.prototype.map.call(opts,function(o){return o.innerText;}).join('. '):el.innerText;
      return raw.replace(/\s+/g,' ').trim();}).filter(Boolean).join('. ');
    if(!text)return;
    /* Long readings go in short pieces: some browsers stop one long utterance after about 15 seconds. */
    var parts=text.match(/[^.!?。]+[.!?。]*\s*/g)||[text],chunks=[],cur='';
    parts.forEach(function(p){if((cur+p).length>180&&cur){chunks.push(cur);cur='';}cur+=p;});if(cur)chunks.push(cur);
    speaking=b;b.setAttribute('aria-pressed','true');
    chunks.forEach(function(c,i){var u=new SpeechSynthesisUtterance(c);u.lang=viVoice.lang;u.voice=viVoice;u.rate=0.9;
      if(i===chunks.length-1)u.onend=function(){if(speaking===b)reset();};u.onerror=function(){if(speaking===b)reset();};synth.speak(u);});});});
  window.addEventListener('pagehide',function(){synth.cancel();});
}

/* ---------- picker ---------- */
if(P==='kids-picker'){
  /* The chosen child is stored only after the server accepted the PIN (store.js reads window.SL_KID). */
  S.set(function(s){s.kidsChild=null;});
}

/* ---------- exit: the server checks the PIN; the keypad only fills the form ---------- */
if(P==='kids-exit'){
  var pf=$('#pin-form');
  if(pf){
    var input=$('#pin-input'),dots=$$('#pin-dots span'),sent=false;
    input.style.position='absolute';input.style.opacity='0';input.style.pointerEvents='none';input.tabIndex=-1;
    $('#pin-dots').hidden=false;$('#pin-pad').hidden=false;$('#pin-submit').hidden=true;
    var paint=function(){dots.forEach(function(d,i){d.style.background=i<input.value.length?'var(--primary)':'transparent';});};
    var type=function(k){if(sent)return;if(k==='back')input.value=input.value.slice(0,-1);else if(input.value.length<4)input.value+=k;paint();
      if(input.value.length===4){sent=true;setTimeout(function(){pf.submit();},120);}};
    $$('[data-k]').forEach(function(b){b.addEventListener('click',function(e){e.__h=true;type(b.dataset.k);});});
    /* Only plain digit keys type: Ctrl/Alt/Cmd + number are browser shortcuts (switch tab), not a PIN. */
    document.addEventListener('keydown',function(e){if(e.ctrlKey||e.metaKey||e.altKey||e.isComposing)return;
      if(e.target.closest&&e.target.closest('#exit-password, details, summary, input:not(#pin-input), textarea'))return;
      if(/^\d$/.test(e.key))type(e.key);else if(e.key==='Backspace')type('back');});
    /* Coming back from the back-forward cache: a new try starts with an empty PIN. */
    window.addEventListener('pageshow',function(ev){if(ev.persisted){sent=false;input.value='';paint();}});
    paint();
  }
}

/* ---------- SQL child pages: today's minutes, study-time heartbeat, the parent's search switch ---------- */
if(P==='kids-home-sql'){
  var c=kc(),dn=$('[data-today]');
  if(c&&dn){var tot=Math.max(1,c.limit+c.extra),pct=Math.min(100,Math.round(c.used*100/tot));dn.style.background='conic-gradient(#FFB020 0 '+pct+'%,var(--surface-2) '+pct+'% 100%)';dn.querySelector('b').innerHTML=c.used+'<small>phút</small>';$('[data-left]').textContent='Còn '+left()+' phút';}
}
if(P==='kids-lesson-sql'){
  var id=$('main').dataset.lesson;
  /* Report visible study time every 30 seconds; the server counts it, caps each report and says when time is up. */
  var beating=false,warned5=false;
  setInterval(function(){if(document.hidden||beating)return;beating=true;var f=new FormData();f.append('seconds','30');
    fetch('/kids-lesson/'+id+'/heartbeat'+kidQuery(),{method:'POST',credentials:'same-origin',headers:{'RequestVerificationToken':window.SL_CSRF||''},body:f})
      .then(beat).then(function(s){beating=false;if(!s)return;window.SL_KID_LEFT=s.left;paintTop();
        if(s.breakDue)UI.toast('Con nghỉ mắt 5 phút rồi học tiếp nhé!');
        if(s.badges&&s.badges.length)UI.toast('Huy hiệu mới: '+s.badges.join(', ')+'!');
        if(!warned5&&s.left>0&&s.left<=5){warned5=true;UI.toast('Còn '+s.left+' phút nữa là hết giờ học nhé!');}
        if(!s.allowed)location.href='/kids-time-up';}).catch(function(){beating=false;});},30000);
}

/* ---------- quiz (SQL): one question at a time, countdown, study-time heartbeat; the server scores ---------- */
if(P==='kids-quiz-sql'){
  var m=$('main'),form=$('#quiz-form'),qs=$$('[data-q]',form),cur=0,sent=false,attempt=m.dataset.attempt;
  var prev=$('[data-prev]'),next=$('[data-next]'),send=$('[data-submit]'),step=$('[data-step]'),bar=$('[data-progress]'),note=$('[data-unanswered]');
  var dots=$$('[data-goto]');
  function answered(f){return !!f.querySelector('input:checked');}
  /* No automatic jump after an answer: a child who also pressed "next" used to skip a question. The dots show which
     questions are answered, and "next" lights up once this one is. */
  function paintState(){var done=qs.filter(answered).length;
    bar.querySelector('i').style.width=Math.round(done*100/qs.length)+'%';
    dots.forEach(function(d,k){var a=answered(qs[k]);d.classList.toggle('done',a);d.classList.toggle('on',k===cur);
      d.setAttribute('aria-label','Câu '+(k+1)+(a?', đã trả lời':', chưa trả lời'));if(k===cur)d.setAttribute('aria-current','step');else d.removeAttribute('aria-current');});
    next.classList.toggle('ready',answered(qs[cur]));}
  function show(i){cur=i;qs.forEach(function(f,k){f.hidden=k!==i;});
    prev.hidden=i===0;next.hidden=i>=qs.length-1;send.hidden=i<qs.length-1;
    if(step)step.textContent='Câu '+(i+1)+' / '+qs.length;
    paintState();
    var first=qs[i].querySelector('input:checked')||qs[i].querySelector('input');if(first&&document.activeElement!==document.body)first.focus();}
  /* Answers survive a reload (F5) of the same attempt: the server's clock keeps running, so they must not be lost. */
  var keep='quiz-'+attempt;
  try{var saved=JSON.parse(sessionStorage.getItem(keep)||'{}');Object.keys(saved).forEach(function(n){var r=form.querySelector('input[name="'+n+'"][value="'+saved[n]+'"]');if(r)r.checked=true;});}catch(x){}
  form.addEventListener('change',function(){var o={};$$('input:checked',form).forEach(function(r){o[r.name]=r.value;});try{sessionStorage.setItem(keep,JSON.stringify(o));}catch(x){}});
  function submitNow(wait){if(sent)return;sent=true;try{sessionStorage.removeItem(keep);}catch(x){}setTimeout(function(){form.submit();},wait||0);}
  if(qs.length>1){bar.hidden=false;show(0);
    prev.addEventListener('click',function(){show(Math.max(0,cur-1));});
    next.addEventListener('click',function(){show(Math.min(qs.length-1,cur+1));});
    dots.forEach(function(d){d.addEventListener('click',function(){show(+d.dataset.goto);});});
    form.addEventListener('change',paintState);}
  form.addEventListener('submit',function(e){if(sent){e.preventDefault();return;}var left=qs.filter(function(f){return !answered(f);}).length;
    if(!left){sent=true;try{sessionStorage.removeItem(keep);}catch(x){}return;}
    e.preventDefault();UI.confirm({title:'Còn '+left+' câu chưa trả lời',text:'Con có muốn nộp bài luôn không?',ok:'Nộp bài',icon:'info'}).then(function(ok){if(ok)submitNow();else{var k=qs.findIndex(function(f){return !answered(f);});if(k>-1&&qs.length>1)show(k);}});});
  /* Countdown from the server's remaining seconds; at zero the sheet is sent as it is. */
  var clock=$('[data-clock]'),secs=m.dataset.seconds===''?null:+m.dataset.seconds;
  if(clock&&secs!=null){var paint=function(){clock.innerHTML='<i class="ic ic-clock"></i>'+Math.floor(secs/60)+':'+('0'+secs%60).slice(-2);};paint();
    /* Count down to a fixed deadline, not by ticks: a background tab or a sleeping phone slows timers, and the server's
       clock keeps running, so the page must never show time that is already gone. */
    var deadline=Date.now()+secs*1000,warned=secs<=60,tick;
    var step=function(){secs=Math.max(0,Math.ceil((deadline-Date.now())/1000));paint();
      if(!warned&&secs<=60){warned=true;UI.toast('Còn 1 phút nữa là hết giờ làm bài!');}
      if(secs<=0){clearInterval(tick);submitNow();}};
    tick=setInterval(step,500);document.addEventListener('visibilitychange',function(){if(!document.hidden)step();});
    if(secs<=0)step();}
  /* Study time counts on quiz pages too; when today's minutes run out the answers are submitted, not lost. */
  var beating=false,warned5=false;
  setInterval(function(){if(document.hidden||sent||beating)return;beating=true;var f=new FormData();f.append('seconds','30');
    fetch('/kids-quiz/'+attempt+'/heartbeat'+kidQuery(),{method:'POST',credentials:'same-origin',headers:{'RequestVerificationToken':window.SL_CSRF||''},body:f})
      .then(beat).then(function(s){beating=false;if(!s)return;window.SL_KID_LEFT=s.left;paintTop();
        if(s.badges&&s.badges.length)UI.toast('Huy hiệu mới: '+s.badges.join(', ')+'!');
        if(!warned5&&s.left>0&&s.left<=5){warned5=true;UI.toast('Còn '+s.left+' phút nữa là hết giờ học nhé!');}
        /* The toast stays readable for a moment before the page leaves. */
        if(!s.allowed){UI.toast('Hết giờ học hôm nay, bài làm được nộp luôn.');submitNow(1500);}}).catch(function(){beating=false;});},30000);
}

});
})();
