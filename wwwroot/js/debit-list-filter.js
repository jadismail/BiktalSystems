(function () {
  'use strict';

  function tokensMatch(haystack, tokens) {
    for (var i = 0; i !== tokens.length; i += 1) {
      if (haystack.indexOf(tokens[i]) === -1) return false;
    }
    return true;
  }

  function applyFilter(input, clearBtn, toggle, meta, emptyRow, rows) {
    var raw = ((input && input.value) || '').trim().toLowerCase();
    var tokens = raw ? raw.split(/\s+/).filter(Boolean) : [];
    var showSettled = !!(toggle && toggle.getAttribute('aria-pressed') === 'true');
    var visible = 0;

    for (var r = 0; r !== rows.length; r += 1) {
      var row = rows[r];
      var isSettled = row.getAttribute('data-bk-settled') === '1';
      var haystack = (row.getAttribute('data-bk-search') || '').toLowerCase();
      var textOk = !tokens.length || tokensMatch(haystack, tokens);
      var show = (showSettled ? isSettled : !isSettled) && textOk;
      row.classList.toggle('d-none', !show);
      if (show) visible += 1;
    }

    if (emptyRow) {
      emptyRow.classList.toggle('d-none', visible !== 0);
      var title = emptyRow.querySelector('.fw-semibold');
      var hint = emptyRow.querySelector('.text-muted');
      if (title && hint) {
        if (tokens.length) {
          title.textContent = showSettled ? 'No settled debits match' : 'No debits match';
          hint.textContent = 'Try another customer or debit number, or clear the filter.';
        } else {
          title.textContent = showSettled ? 'No settled debits' : 'No open debits';
          hint.textContent = showSettled
            ? 'Settled debits will show here.'
            : 'Settled debits stay hidden until you click Settled.';
        }
      }
    }

    if (meta) {
      var openN = parseInt(meta.getAttribute('data-open') || '0', 10) || 0;
      var settledN = parseInt(meta.getAttribute('data-settled') || '0', 10) || 0;
      var pool = showSettled ? settledN : openN;
      if (tokens.length) {
        meta.innerHTML =
          'Showing <strong>' + visible + '</strong> of <strong>' + pool + '</strong> ' +
          (showSettled ? 'settled' : pool === 1 ? 'debit' : 'debits');
      } else if (showSettled) {
        meta.innerHTML = '<strong>' + settledN + '</strong> settled';
      } else {
        meta.innerHTML =
          '<strong>' + openN + '</strong> ' + (openN === 1 ? 'debit' : 'debits');
      }
    }

    if (clearBtn) {
      clearBtn.classList.toggle('d-none', !raw.length);
    }

    if (toggle) {
      toggle.classList.toggle('is-active', showSettled);
      toggle.setAttribute('title', showSettled ? 'Show open debits' : 'Show settled debits');
    }
  }

  function init() {
    var input = document.getElementById('bk-debit-filter');
    var clearBtn = document.getElementById('bk-debit-filter-clear');
    var toggle = document.getElementById('bk-debit-settled-toggle');
    var meta = document.getElementById('bk-debit-count-meta');
    var emptyRow = document.getElementById('bk-debit-filter-empty');
    var rows = document.querySelectorAll('tbody tr.bk-debit-row');
    if (!toggle || !rows.length) return;

    function apply() {
      applyFilter(input, clearBtn, toggle, meta, emptyRow, rows);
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
    if (toggle) {
      toggle.addEventListener('click', function () {
        var on = toggle.getAttribute('aria-pressed') === 'true';
        toggle.setAttribute('aria-pressed', on ? 'false' : 'true');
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
