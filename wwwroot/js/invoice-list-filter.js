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
    var showAccepted = !!(toggle && toggle.getAttribute('aria-pressed') === 'true');
    var visible = 0;

    for (var r = 0; r !== rows.length; r += 1) {
      var row = rows[r];
      var isAccepted = row.getAttribute('data-bk-accepted') === '1';
      var supplier = (row.getAttribute('data-bk-supplier') || '').toLowerCase();
      var textOk = !tokens.length || tokensMatch(supplier, tokens);
      var show = (showAccepted ? isAccepted : !isAccepted) && textOk;
      row.classList.toggle('d-none', !show);
      if (show) visible += 1;
    }

    if (emptyRow) {
      emptyRow.classList.toggle('d-none', visible !== 0);
      var title = emptyRow.querySelector('.fw-semibold');
      var hint = emptyRow.querySelector('.text-muted');
      if (title && hint) {
        if (tokens.length) {
          title.textContent = showAccepted ? 'No accepted invoices match' : 'No invoices match';
          hint.textContent = 'Try another supplier name, or clear the filter.';
        } else {
          title.textContent = showAccepted ? 'No accepted invoices' : 'No open invoices';
          hint.textContent = showAccepted
            ? 'Accepted invoices will show here.'
            : 'Accepted invoices stay hidden until you click Accepted.';
        }
      }
    }

    if (meta) {
      var openN = parseInt(meta.getAttribute('data-open') || '0', 10) || 0;
      var acceptedN = parseInt(meta.getAttribute('data-accepted') || '0', 10) || 0;
      var pool = showAccepted ? acceptedN : openN;
      if (tokens.length) {
        meta.innerHTML =
          'Showing <strong>' + visible + '</strong> of <strong>' + pool + '</strong> ' +
          (showAccepted ? 'accepted' : pool === 1 ? 'invoice' : 'invoices');
      } else if (showAccepted) {
        meta.innerHTML = '<strong>' + acceptedN + '</strong> accepted';
      } else {
        meta.innerHTML =
          '<strong>' + openN + '</strong> ' + (openN === 1 ? 'invoice' : 'invoices');
      }
    }

    if (clearBtn) {
      clearBtn.classList.toggle('d-none', !raw.length);
    }

    if (toggle) {
      toggle.classList.toggle('is-active', showAccepted);
      toggle.setAttribute('title', showAccepted ? 'Show open invoices' : 'Show accepted invoices');
    }
  }

  function init() {
    var input = document.getElementById('bk-po-supplier-filter');
    var clearBtn = document.getElementById('bk-po-supplier-filter-clear');
    var toggle = document.getElementById('bk-po-accepted-toggle');
    var meta = document.getElementById('bk-po-count-meta');
    var emptyRow = document.getElementById('bk-po-filter-empty');
    var rows = document.querySelectorAll('tbody tr.bk-po-invoice-row');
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
