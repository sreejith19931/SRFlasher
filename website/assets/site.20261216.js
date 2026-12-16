(function () {
  'use strict';

  var reduce = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
  var docEl = document.documentElement;

  function scrollToEl(el) {
    if (!el) return;
    el.scrollIntoView({ behavior: reduce ? 'auto' : 'smooth', block: 'start' });
  }

  // Scroll progress bar and sticky-nav border.
  var bar = document.getElementById('progress');
  var nav = document.getElementById('nav');
  function onScroll() {
    var max = docEl.scrollHeight - docEl.clientHeight;
    var p = max > 0 ? docEl.scrollTop / max : 0;
    if (bar) bar.style.width = (p * 100) + '%';
    if (nav) nav.classList.toggle('scrolled', docEl.scrollTop > 12);
  }
  window.addEventListener('scroll', onScroll, { passive: true });
  window.addEventListener('resize', onScroll, { passive: true });
  onScroll();

  // Mobile menu: real button with aria-expanded, Escape to close.
  var menuBtn = document.getElementById('menuBtn');
  var navlinks = document.getElementById('navlinks');
  function setMenu(open) {
    if (!menuBtn || !navlinks) return;
    navlinks.classList.toggle('open', open);
    menuBtn.setAttribute('aria-expanded', open ? 'true' : 'false');
    menuBtn.setAttribute('aria-label', open ? 'Close menu' : 'Open menu');
  }
  if (menuBtn && navlinks) {
    menuBtn.addEventListener('click', function () {
      setMenu(menuBtn.getAttribute('aria-expanded') !== 'true');
    });
    navlinks.addEventListener('click', function (e) {
      if (e.target.closest && e.target.closest('a')) setMenu(false);
    });
    document.addEventListener('keydown', function (e) {
      if (e.key === 'Escape' && menuBtn.getAttribute('aria-expanded') === 'true') {
        setMenu(false);
        menuBtn.focus();
      }
    });
  }

  // Copy the certutil command.
  var copyBtn = document.getElementById('copyCmd');
  var copyStatus = document.getElementById('copyStatus');
  if (copyBtn) {
    copyBtn.addEventListener('click', function () {
      var cmdEl = document.querySelector('[data-release="certutil"]');
      var text = cmdEl ? cmdEl.textContent.trim() : '';
      function done(ok) {
        if (copyStatus) copyStatus.textContent = ok ? 'Command copied.' : 'Copy failed. Select the command and copy it.';
        copyBtn.textContent = ok ? 'Copied' : 'Copy failed';
        window.setTimeout(function () { copyBtn.textContent = 'Copy command'; }, 2200);
      }
      if (navigator.clipboard && window.isSecureContext) {
        navigator.clipboard.writeText(text).then(function () { done(true); }, function () { done(false); });
      } else {
        try {
          var range = document.createRange();
          range.selectNodeContents(cmdEl);
          var sel = window.getSelection();
          sel.removeAllRanges();
          sel.addRange(range);
          var ok = document.execCommand('copy');
          sel.removeAllRanges();
          done(ok);
        } catch (e) {
          done(false);
        }
      }
    });
  }

  // Section links and active nav state.
  var SECTIONS = [
    ['screenshots', 'Proof'],
    ['features', 'Features'],
    ['download', 'Download'],
    ['devices', 'Devices'],
    ['safety', 'Safety'],
    ['changelog', 'Changelog'],
    ['faq', 'FAQ']
  ];

  var rail = document.getElementById('rail');
  var railButtons = [];

  function setCurrent(id) {
    var currentIndex = SECTIONS.findIndex(function (s) { return s[0] === id; });
    railButtons.forEach(function (btn) {
      var target = btn.getAttribute('data-target');
      var active = target === id;
      if (active) btn.setAttribute('aria-current', 'true');
      else btn.removeAttribute('aria-current');
      btn.classList.toggle('done', SECTIONS.findIndex(function (s) { return s[0] === target; }) < currentIndex);
    });
    document.querySelectorAll('#navlinks a[href^="#"]').forEach(function (a) {
      if (id && a.getAttribute('href') === '#' + id) a.setAttribute('aria-current', 'location');
      else a.removeAttribute('aria-current');
    });
  }

  if (rail) {
    SECTIONS.forEach(function (s, i) {
      var btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'rail-step';
      btn.setAttribute('data-target', s[0]);
      btn.setAttribute('aria-label', 'Go to ' + s[1]);
      btn.setAttribute('title', s[1]);
      var dot = document.createElement('span');
      dot.className = 'dot';
      dot.setAttribute('aria-hidden', 'true');
      dot.textContent = String(i + 1);
      var lbl = document.createElement('span');
      lbl.className = 'lbl';
      lbl.textContent = s[1];
      btn.appendChild(dot);
      btn.appendChild(lbl);
      btn.addEventListener('click', function () {
        scrollToEl(document.getElementById(s[0]));
      });
      rail.appendChild(btn);
      railButtons.push(btn);
    });

    var current = null;

    if ('IntersectionObserver' in window) {
      var io = new IntersectionObserver(function (entries) {
        entries.forEach(function (en) {
          if (en.isIntersecting) {
            current = en.target.id;
            setCurrent(current);
          }
        });
      }, { rootMargin: '-40% 0px -50% 0px', threshold: 0 });
      SECTIONS.forEach(function (s) {
        var el = document.getElementById(s[0]);
        if (el) io.observe(el);
      });
    }
  }

  // The rail appears after the hero and stays out of the way on small screens.
  var hero = document.querySelector('.hero');
  var footer = document.querySelector('footer');
  function updateRail() {
    if (!rail || !hero) return;
    var trigger = hero.offsetTop + hero.offsetHeight - 120;
    var footerTop = footer ? footer.getBoundingClientRect().top + window.scrollY : Infinity;
    var nearFooter = window.scrollY + window.innerHeight > footerTop + 80;
    rail.classList.toggle('show', window.scrollY > trigger && !nearFooter);
  }
  window.addEventListener('scroll', updateRail, { passive: true });
  window.addEventListener('resize', updateRail, { passive: true });
  updateRail();

  // Keep the mobile menu closed when the viewport grows past the breakpoint.
  if (window.matchMedia) {
    var wide = window.matchMedia('(min-width: 901px)');
    var onWide = function (e) { if (e.matches) setMenu(false); };
    if (wide.addEventListener) wide.addEventListener('change', onWide);
    else if (wide.addListener) wide.addListener(onWide);
  }
})();
