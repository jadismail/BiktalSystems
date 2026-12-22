(function () {
  'use strict';

  function tokensMatch(haystack, tokens) {
    for (var i = 0; i !== tokens.length; i += 1) {
      if (haystack.indexOf(tokens[i]) === -1) return false;
    }
    return true;
  }

  function applyFilter(input, clearBtn, stockBtn, meta, emptyRow, rows) {
    var raw = (input.value || '').trim().toLowerCase();
    var tokens = raw ? raw.split(/\s+/).filter(Boolean) : [];
    var showOut = !!(stockBtn && stockBtn.getAttribute('aria-pressed') === 'true');

    var visible = 0;
    for (var r = 0; r !== rows.length; r += 1) {
      var row = rows[r];
      var isOut = row.getAttribute('data-bk-sold') === '1';
      var hay = (row.getAttribute('data-bk-search') || '').toLowerCase();
      var textOk = !tokens.length || tokensMatch(hay, tokens);
      var show = showOut ? isOut && textOk : !isOut && textOk;

      row.classList.toggle('d-none', !show);
      if (show) visible += 1;
    }

    if (emptyRow) {
      emptyRow.classList.toggle('d-none', visible !== 0);
    }

    if (meta) {
      var activeN = parseInt(meta.getAttribute('data-active') || '0', 10) || 0;
      var outN = parseInt(meta.getAttribute('data-sold') || '0', 10) || 0;
      if (showOut) {
        meta.innerHTML = tokens.length
          ? 'Showing <strong>' + visible + '</strong> of <strong>' + outN + '</strong> out of stock'
          : '<strong>' + outN + '</strong> out of stock';
      } else if (!tokens.length) {
        meta.innerHTML = '<strong>' + activeN + '</strong> active';
      } else {
        meta.innerHTML =
          'Showing <strong>' + visible + '</strong> of <strong>' + activeN + '</strong> active';
      }
    }

    if (clearBtn) {
      clearBtn.classList.toggle('d-none', !raw.length);
    }

    if (stockBtn) {
      stockBtn.classList.toggle('is-active', showOut);
      stockBtn.setAttribute('title', showOut ? 'Show in-stock parts' : 'Show out of stock parts');
    }
  }

  function init() {
    var input = document.getElementById('bk-repair-parts-search-q');
    var clearBtn = document.getElementById('bk-repair-parts-search-clear');
    var stockBtn = document.getElementById('bk-repair-parts-stock-toggle');
    var meta = document.getElementById('bk-repair-parts-count-meta');
    var emptyRow = document.getElementById('bk-repair-parts-filter-empty');
    var rows = document.querySelectorAll('tbody tr.bk-repair-part-row');
    if (!rows.length) return;

    function apply() {
      applyFilter(input, clearBtn, stockBtn, meta, emptyRow, rows);
    }

    if (input) {
      input.addEventListener('input', apply);
      input.addEventListener('search', apply);
    }
    if (clearBtn && input) {
      clearBtn.addEventListener('click', function () {
        input.value = '';
        input.focus();
        apply();
      });
    }
    if (stockBtn) {
      stockBtn.addEventListener('click', function () {
        var on = stockBtn.getAttribute('aria-pressed') === 'true';
        stockBtn.setAttribute('aria-pressed', on ? 'false' : 'true');
        apply();
      });
    }
    apply();
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', init);
  } else {
    init();
  }
})();
