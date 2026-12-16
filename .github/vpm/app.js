// haetae.rerac.dev: language, copy, scroll animation, and the versions read from this site's own index.json.
// Listing text is only ever set as textContent; a link is kept only when it points at this repository's releases.
(function () {
  'use strict';
  var root = document.documentElement;
  root.classList.remove('no-js');
  var RELEASES = 'https://github.com/Project-Haetae/core/releases/download/';
  var still = window.matchMedia && matchMedia('(prefers-reduced-motion: reduce)').matches;

  function setLang(l) {
    root.setAttribute('data-lang', l);
    root.setAttribute('lang', l);
    var bs = document.querySelectorAll('[data-set-lang]');
    for (var i = 0; i < bs.length; i++) bs[i].setAttribute('aria-pressed', String(bs[i].getAttribute('data-set-lang') === l));
    try { localStorage.setItem('haetae-lang', l); } catch (e) { }
  }
  var saved = null;
  try { saved = localStorage.getItem('haetae-lang'); } catch (e) { }
  setLang(saved === 'ko' || saved === 'ja' ? saved : ((navigator.language || '').toLowerCase().indexOf('ja') === 0 ? 'ja' : 'ko'));

  document.addEventListener('DOMContentLoaded', function () {
    var bs = document.querySelectorAll('[data-set-lang]');
    for (var i = 0; i < bs.length; i++) bs[i].addEventListener('click', function () { setLang(this.getAttribute('data-set-lang')); });
    setLang(root.getAttribute('data-lang'));

    var cs = document.querySelectorAll('[data-copy]');
    for (var j = 0; j < cs.length; j++) cs[j].addEventListener('click', function () {
      var b = this, text = document.getElementById(b.getAttribute('data-copy')).textContent.trim();
      if (navigator.clipboard && navigator.clipboard.writeText)
        navigator.clipboard.writeText(text).then(function () { b.classList.add('done'); setTimeout(function () { b.classList.remove('done'); }, 1600); }, function () { });
    });

    reveals();
    versions();
  });

  function reveals() {
    var els = document.querySelectorAll('.reveal');
    if (still || !('IntersectionObserver' in window)) { for (var i = 0; i < els.length; i++) els[i].classList.add('shown'); return; }
    var io = new IntersectionObserver(function (es) {
      es.forEach(function (e) { if (e.isIntersecting) { e.target.classList.add('shown'); io.unobserve(e.target); } });
    }, { threshold: .2 });
    for (var j = 0; j < els.length; j++) io.observe(els[j]);
  }

  function el(tag, cls, text) {
    var e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text != null) e.textContent = String(text);
    return e;
  }
  function cmp(a, b) {
    var pa = a.split('-'), pb = b.split('-'), na = pa[0].split('.'), nb = pb[0].split('.');
    for (var i = 0; i < 3; i++) { var d = (parseInt(nb[i], 10) || 0) - (parseInt(na[i], 10) || 0); if (d) return d; }
    if (pa.length !== pb.length) return pa.length - pb.length;
    return b < a ? -1 : b > a ? 1 : 0;
  }

  function versions() {
    var box = document.getElementById('pkg-list');
    fetch('index.json', { cache: 'no-cache', credentials: 'omit' })
      .then(function (r) { if (!r.ok) throw new Error(r.status); return r.json(); })
      .then(function (listing) {
        var vs = listing && listing.packages && listing.packages['dev.rerac.haetae'] && listing.packages['dev.rerac.haetae'].versions || {};
        Object.keys(vs).sort(cmp).slice(0, 5).forEach(function (k) {
          var m = vs[k] || {};
          var row = el('div', 'ver');
          row.appendChild(el('span', 'v', k));
          var sha = el('span', 'sha', m.zipSHA256 ? 'sha256 ' + m.zipSHA256 : '');
          if (m.zipSHA256) sha.title = m.zipSHA256;
          row.appendChild(sha);
          if (typeof m.url === 'string' && m.url.indexOf(RELEASES) === 0) {
            var a = el('a', null, 'zip ↓'); a.href = m.url; a.rel = 'noopener';
            row.appendChild(a);
          } else row.appendChild(el('span'));
          box.appendChild(row);
        });
      })
      .catch(function () { });
  }
})();
