/**
 * Repair tickets list filter — barcode, ticket #, device, customer, phone.
 * Delivered tickets stay hidden until the Delivered toggle is on.
 * Barcode scanners type into the search box and usually send Enter.
 */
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
    var showDelivered = !!(toggle && toggle.getAttribute('aria-pressed') === 'true');
    var visible = 0;

    for (var r = 0; r !== rows.length; r += 1) {
      var row = rows[r];
      var isDelivered = row.getAttribute('data-bk-delivered') === '1';
      var haystack = (row.getAttribute('data-bk-search') || '').toLowerCase();
      var textOk = !tokens.length || tokensMatch(haystack, tokens);
      var show = (showDelivered ? isDelivered : !isDelivered) && textOk;
      row.classList.toggle('d-none', !show);
      if (show) visible += 1;
    }

    if (emptyRow) {
      emptyRow.classList.toggle('d-none', visible !== 0);
      var title = emptyRow.querySelector('.fw-semibold');
      var hint = emptyRow.querySelector('.text-muted');
      if (title && hint) {
        if (tokens.length) {
          title.textContent = showDelivered ? 'No delivered tickets match' : 'No tickets match';
          hint.textContent = 'Try a barcode, phone, customer, or device name.';
        } else {
          title.textContent = showDelivered ? 'No delivered tickets' : 'No open tickets';
          hint.textContent = showDelivered
            ? 'Delivered tickets will show here.'
            : 'Delivered tickets stay hidden until you click Delivered.';
        }
      }
    }

    if (meta) {
      var openN = parseInt(meta.getAttribute('data-open') || '0', 10) || 0;
      var deliveredN = parseInt(meta.getAttribute('data-delivered') || '0', 10) || 0;
      var pool = showDelivered ? deliveredN : openN;
      if (tokens.length) {
        meta.innerHTML =
          'Showing <strong>' +
          visible +
          '</strong> of <strong>' +
          pool +
          '</strong> ' +
          (showDelivered ? 'delivered' : pool === 1 ? 'ticket' : 'tickets');
      } else if (showDelivered) {
        meta.innerHTML = '<strong>' + deliveredN + '</strong> delivered';
      } else {
        meta.innerHTML =
          '<strong>' + openN + '</strong> ' + (openN === 1 ? 'ticket' : 'tickets');
      }
    }

    if (clearBtn) {
      clearBtn.classList.toggle('d-none', !raw.length);
    }

    if (toggle) {
      toggle.classList.toggle('is-active', showDelivered);
      toggle.setAttribute('title', showDelivered ? 'Show open tickets' : 'Show delivered tickets');
    }

    return visible;
  }

  function init() {
    var input = document.getElementById('bk-repair-tickets-search-q');
    var clearBtn = document.getElementById('bk-repair-tickets-search-clear');
    var toggle = document.getElementById('bk-repair-delivered-toggle');
    var meta = document.getElementById('bk-repair-tickets-count-meta');
    var emptyRow = document.getElementById('bk-repair-tickets-filter-empty');
    var rows = document.querySelectorAll('tbody tr.bk-repair-row');
    if (!toggle || !rows.length) return;

    function apply() {
      return applyFilter(input, clearBtn, toggle, meta, emptyRow, rows);
    }

    if (input) {
      input.addEventListener('input', apply);
      input.addEventListener('search', apply);
      input.addEventListener('keydown', function (e) {
        if (e.key !== 'Enter') return;
        e.preventDefault();
        apply();
        var matches = Array.prototype.slice.call(
          document.querySelectorAll('[data-bk-repair-card]:not(.d-none)')
        );
        if (!matches.length) return;
        var href = matches[0].getAttribute('data-href');
        var link =
          matches[0].tagName === 'A'
            ? matches[0]
            : matches[0].querySelector('a[href]');
        if (matches.length === 1) {
          if (href) {
            window.location.href = href;
            return;
          }
          if (link) window.location.href = link.href;
          return;
        }
        if (link) link.focus();
      });
    }

    if (clearBtn && input) {
      clearBtn.addEventListener('click', function () {
        input.value = '';
        input.focus();
        apply();
      });
    }

    toggle.addEventListener('click', function () {
      var on = toggle.getAttribute('aria-pressed') === 'true';
      toggle.setAttribute('aria-pressed', on ? 'false' : 'true');
      apply();
    });

    apply();
    if (input) input.focus();
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', init);
  } else {
    init();
  }
})();
