(function () {
  'use strict';

  function openRow(row) {
    var href = row && row.getAttribute('data-href');
    if (href) window.location.href = href;
  }

  function isInteractive(target) {
    return !!(target && target.closest('a, button, form, input, select, textarea, label'));
  }

  function init() {
    var rows = document.querySelectorAll('tr.bk-repair-row[data-href]');
    if (!rows.length) return;

    rows.forEach(function (row) {
      row.addEventListener('click', function (e) {
        if (isInteractive(e.target)) return;
        openRow(row);
      });
      row.addEventListener('keydown', function (e) {
        if (e.key !== 'Enter' && e.key !== ' ') return;
        if (isInteractive(e.target)) return;
        e.preventDefault();
        openRow(row);
      });
    });
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', init);
  } else {
    init();
  }
})();
