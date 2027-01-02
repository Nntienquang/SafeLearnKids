/* SafeLearn Kids · admin area (Areas/Admin) */
(function(){
'use strict';
var S=KL,UI=window.UI,$=UI.$,$$=UI.$$,esc=S.esc;
function body(html){var m=$('.main'),h=$('.head',m);Array.prototype.slice.call(m.children).forEach(function(x){if(x!==h&&!x.hasAttribute('data-keep')&&h.compareDocumentPosition(x)&4)x.remove();});var d=document.createElement('div');d.innerHTML=html;m.appendChild(d);return d;}
function hashScore(n){var h=0;for(var i=0;i<n.length;i++)h=(h*31+n.charCodeAt(i))%1000;return 42+h%52;}
var DRAFT={hinhhoc:1,tadovat:1};
function kind(k){return k==='Video'?'playc':k==='Quiz'?'target':'book';}
document.addEventListener('kl:ui',function(){
var P=UI.PAGE,st=S.get();


/* Question form: true/false has two fixed answers, other types up to four. */
if(P==='admin-questions-sql'){
  var ty=$('#q-type');
  if(ty&&!ty.disabled)ty.addEventListener('change',function(){var tf=ty.value==='TrueFalse',on=tf?'truefalse':'choice';
    [['choice',!tf],['truefalse',tf]].forEach(function(p){var box=$('[data-options="'+p[0]+'"]');box.hidden=!p[1];$$('input',box).forEach(function(i){i.disabled=!p[1];});});
    if(!$('[data-options="'+on+'"] input[type=radio]:checked')){var first=$('[data-options="'+on+'"] input[type=radio]');if(first)first.checked=true;}});
}

/* Forms marked data-confirm: handled for every page in ui.js. */

/* A background sync is running: reload until it is done (the server clears the mark). Stops after ~3 minutes.
   Storage may be blocked (BUG-071) and the count is per page. The reload waits while the admin is typing, has
   changed a field, or has a dialog open, so nothing half-written is lost (BUG-072). */
function store(op,key,value){try{return op==='get'?sessionStorage.getItem(key):op==='set'?sessionStorage.setItem(key,value):sessionStorage.removeItem(key);}catch(e){return null;}}
var refresh=$('[data-auto-refresh]'),refreshKey='sl-refresh:'+location.pathname+location.search;
if(refresh){
  var tries=+(store('get',refreshKey)||0),edited=false;
  document.addEventListener('input',function(e){if(e.target.closest('form'))edited=true;},true);
  var busy=function(){var a=document.activeElement;
    return edited||!!(a&&a.matches&&a.matches('input:not([type=hidden]):not([type=checkbox]):not([type=radio]),textarea,select'))||!!$('.sl-modal.on, dialog[open], [role=dialog]:not([hidden])');};
  var later=function(){if(tries>=45)return;
    setTimeout(function(){if(busy()){later();return;}store('set',refreshKey,String(tries+1));location.reload();},+refresh.dataset.autoRefresh||5000);};
  later();
}
else store('remove',refreshKey);

/* Question form: ask AI for a child-friendly draft of "explain it another way". It only fills the box; the admin saves. */
var draftBtn=$('[data-kid-draft]');
if(draftBtn){
  var box=$('#KidExplanation'),by=$('#KidExplanationBy'),note=$('[data-kid-draft-note]'),form=draftBtn.closest('form');
  draftBtn.addEventListener('click',function(){
    if(!box.value.trim())return draft();
    UI.confirm({title:'Thay nội dung đang có trong ô bằng bản AI soạn?',ok:'Thay',icon:'sparkles'}).then(function(yes){if(yes)draft();});
  });
  var draft=function(){
    var data=new FormData();data.append('__RequestVerificationToken',$('input[name=__RequestVerificationToken]',form).value);
    draftBtn.disabled=true;note.textContent='Đang soạn…';
    fetch(draftBtn.dataset.kidDraft,{method:'POST',body:data,credentials:'same-origin'}).then(function(r){if(!r.ok)throw new Error(r.status);return r.json();}).then(function(d){
      if(d.error||!d.text){note.textContent=d.error||'Chưa soạn được, hãy thử lại hoặc tự viết.';return;}
      box.value=d.text;drafted=d.text;by.value=d.model;note.textContent='Bản nháp của '+d.model+'. Hãy đọc, sửa nếu cần rồi bấm Lưu câu hỏi.';box.focus();
    }).catch(function(){note.textContent='Chưa soạn được, hãy thử lại hoặc tự viết.';}).then(function(){draftBtn.disabled=false;});
  };
  /* Once the admin rewrites the AI draft, the explanation is theirs (BUG-090). */
  var drafted=null;box.addEventListener('input',function(){if(!box.value.trim()||box.value!==drafted)by.value='';});
}

/* Video queue: tick several videos, approve or block them at once. The server checks the reason for blocking. */
var bulk=$('[data-bulk]');
if(bulk){
  var picks=$$('[data-bulk-pick]'),all=$('[data-bulk-all]',bulk),count=$('[data-bulk-count]',bulk);
  var paint=function(){var n=picks.filter(function(p){return p.checked;}).length;count.textContent=n+' video đã chọn';all.checked=n>0&&n===picks.length;all.indeterminate=n>0&&n<picks.length;};
  all.addEventListener('change',function(){picks.forEach(function(p){p.checked=all.checked;});paint();});
  picks.forEach(function(p){p.addEventListener('change',paint);});
  bulk.addEventListener('submit',function(e){
    if(!picks.some(function(p){return p.checked;})){e.preventDefault();UI.toast('Hãy tick chọn ít nhất một video.','err');return;}
    var by=e.submitter,note=$('[name=note]',bulk);
    if(by&&by.value==='Blocked'&&!note.value.trim()){e.preventDefault();note.focus();UI.toast('Hãy ghi lý do chặn.','err');}
  });
  paint();
}

/* Lesson editor: show only the fields of the chosen content kind. */
if(P==='admin-lesson-sql'){
  var kind=$('[data-content-kind]');
  function showKind(){$$('[data-for]').forEach(function(f){var on=f.dataset.for.split(' ').indexOf(kind.value)>-1;f.hidden=!on;$$('input,select,textarea',f).forEach(function(i){i.disabled=!on;});});}
  if(kind){kind.addEventListener('change',showKind);showKind();}
  /* Grade list: only the grades the chosen subject is offered for (the server checks this too). */
  var grade=$('[data-grade-for]'),subj=grade&&$('#'+grade.dataset.gradeFor);
  function showGrades(){var opt=subj.options[subj.selectedIndex],ok=opt&&opt.dataset.grades!=null?opt.dataset.grades.split(',').filter(Boolean):null;
    $$('option',grade).forEach(function(o){var on=!ok||ok.indexOf(o.value)>-1;o.hidden=!on;o.disabled=!on;});
    var cur=grade.options[grade.selectedIndex];if(cur&&cur.disabled){var first=$$('option',grade).filter(function(o){return !o.disabled;})[0];if(first)grade.value=first.value;}}
  if(grade&&subj){subj.addEventListener('change',showGrades);showGrades();}
}

});
})();
