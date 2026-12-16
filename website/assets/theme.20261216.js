(function () {
  var doc = document.documentElement;
  doc.classList.add('js');

  var KEY = 'srflasher-theme';
  var stored = null;
  try { stored = localStorage.getItem(KEY); } catch (e) {}
  var mq = window.matchMedia ? window.matchMedia('(prefers-color-scheme: light)') : null;
  var theme = (stored === 'light' || stored === 'dark') ? stored : (mq && mq.matches ? 'light' : 'dark');

  function apply(t) {
    doc.setAttribute('data-theme', t);
    doc.style.colorScheme = t;
    var meta = document.getElementById('themeColor');
    if (meta) meta.setAttribute('content', t === 'light' ? '#f6f7fb' : '#07090e');
  }

  apply(theme);

  function storedTheme() {
    try {
      var s = localStorage.getItem(KEY);
      return (s === 'light' || s === 'dark') ? s : null;
    } catch (e) {
      return null;
    }
  }

  document.addEventListener('DOMContentLoaded', function () {
    apply(theme);
    var btn = document.getElementById('themeToggle');

    function sync() {
      if (!btn) return;
      var next = doc.getAttribute('data-theme') === 'light' ? 'dark' : 'light';
      btn.setAttribute('aria-label', 'Switch to ' + next + ' theme');
      btn.setAttribute('title', 'Switch to ' + next + ' theme');
    }

    function set(t, persist) {
      theme = t;
      if (persist) {
        try { localStorage.setItem(KEY, t); } catch (e) {}
      }
      apply(t);
      sync();
    }

    if (btn) {
      btn.addEventListener('click', function () {
        set(doc.getAttribute('data-theme') === 'light' ? 'dark' : 'light', true);
      });
    }

    if (mq) {
      var onChange = function (e) {
        if (storedTheme() === null) {
          theme = e.matches ? 'light' : 'dark';
          apply(theme);
          sync();
        }
      };
      if (mq.addEventListener) mq.addEventListener('change', onChange);
      else if (mq.addListener) mq.addListener(onChange);
    }

    sync();
  });
})();
