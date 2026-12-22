/**
 * Searchable dropdown for native select fields.
 * Keeps the original select in the form so posted values and validation stay the same.
 */
(function () {
  "use strict";

  function normalize(value) {
    return String(value ?? "").trim().toLowerCase();
  }

  function tokenMatch(haystack, query) {
    var tokens = normalize(query).split(/\s+/).filter(Boolean);
    if (!tokens.length) return true;
    var hay = normalize(haystack);
    return tokens.every(function (token) {
      return hay.indexOf(token) !== -1;
    });
  }

  function optionLabel(option) {
    return (option && (option.textContent || option.label || option.value)) || "";
  }

  function selectedLabel(select) {
    var option = select.options[select.selectedIndex];
    if (!option || !option.value) return "";
    return optionLabel(option);
  }

  function enhance(select) {
    if (!select || select.disabled || select.dataset.bkSearchReady === "1") return;
    select.dataset.bkSearchReady = "1";

    var wasRequired = select.required;
    var placeholder =
      select.getAttribute("data-bk-search-placeholder") ||
      optionLabel(select.querySelector('option[value=""]')) ||
      "Search…";

    var wrap = document.createElement("div");
    wrap.className = "bk-combo bk-search-select";

    var field = document.createElement("div");
    field.className = "bk-combo-field";

    var icon = document.createElement("i");
    icon.className = "bi bi-search bk-combo-icon";
    icon.setAttribute("aria-hidden", "true");

    var input = document.createElement("input");
    input.type = "text";
    input.className = "form-control bk-combo-input";
    input.id = (select.id || "bk-search-select") + "-search";
    input.autocomplete = "off";
    input.spellcheck = false;
    input.placeholder = placeholder;
    input.setAttribute("role", "combobox");
    input.setAttribute("aria-autocomplete", "list");
    input.setAttribute("aria-expanded", "false");
    input.setAttribute("aria-haspopup", "listbox");

    var dropdown = document.createElement("div");
    dropdown.className = "bk-combo-dd d-none";
    dropdown.id = input.id + "-list";
    dropdown.setAttribute("role", "listbox");
    input.setAttribute("aria-controls", dropdown.id);

    field.appendChild(icon);
    field.appendChild(input);
    wrap.appendChild(field);
    wrap.appendChild(dropdown);

    select.classList.add("bk-search-select-native");
    select.setAttribute("tabindex", "-1");
    select.setAttribute("aria-hidden", "true");
    if (wasRequired) {
      select.required = false;
      input.required = true;
    }

    select.parentNode.insertBefore(wrap, select.nextSibling);

    var label = select.id ? document.querySelector('label[for="' + select.id + '"]') : null;
    if (label) label.setAttribute("for", input.id);

    var activeIndex = -1;
    var visible = [];
    var open = false;

    function options() {
      return Array.prototype.slice.call(select.options);
    }

    function syncInput() {
      input.value = selectedLabel(select);
      input.setCustomValidity("");
    }

    function placeDropdown() {
      var rect = input.getBoundingClientRect();
      dropdown.classList.add("is-fixed");
      dropdown.style.left = rect.left + "px";
      dropdown.style.top = rect.bottom + 4 + "px";
      dropdown.style.width = rect.width + "px";
    }

    function hide() {
      open = false;
      activeIndex = -1;
      input.setAttribute("aria-expanded", "false");
      dropdown.classList.add("d-none");
      dropdown.classList.remove("is-fixed");
      dropdown.style.left = "";
      dropdown.style.top = "";
      dropdown.style.width = "";
      if (dropdown.parentNode !== wrap) wrap.appendChild(dropdown);
    }

    function render() {
      var query = input.value;
      var current = selectedLabel(select);
      if (normalize(query) === normalize(current)) query = "";

      visible = options().filter(function (option) {
        return tokenMatch(optionLabel(option), query);
      });

      if (!visible.length) {
        dropdown.innerHTML = '<div class="bk-combo-empty">No matches</div>';
        activeIndex = -1;
      } else {
        dropdown.innerHTML = visible
          .map(function (option, index) {
            var selected = option.value === select.value;
            return (
              '<button type="button" class="bk-combo-item' +
              (index === activeIndex ? " is-active" : "") +
              (selected ? " is-selected" : "") +
              '" role="option" data-value="' +
              String(option.value).replace(/"/g, "&quot;") +
              '"><span class="bk-combo-item-title">' +
              String(optionLabel(option))
                .replace(/&/g, "&amp;")
                .replace(/</g, "&lt;")
                .replace(/>/g, "&gt;") +
              "</span></button>"
            );
          })
          .join("");
      }

      open = true;
      input.setAttribute("aria-expanded", "true");
      if (dropdown.parentNode !== document.body) document.body.appendChild(dropdown);
      dropdown.classList.remove("d-none");
      placeDropdown();

      var active = dropdown.querySelector(".bk-combo-item.is-active");
      if (active && typeof active.scrollIntoView === "function") {
        active.scrollIntoView({ block: "nearest" });
      }
    }

    function choose(option) {
      if (!option) return;
      select.value = option.value;
      select.dispatchEvent(new Event("change", { bubbles: true }));
      syncInput();
      hide();
    }

    function commitTypedValue() {
      var typed = normalize(input.value);
      if (!typed) {
        if (!wasRequired) {
          select.value = "";
          select.dispatchEvent(new Event("change", { bubbles: true }));
        }
        syncInput();
        return;
      }

      var exact = options().find(function (option) {
        return normalize(optionLabel(option)) === typed;
      });
      if (exact) {
        choose(exact);
        return;
      }

      syncInput();
    }

    function openList() {
      render();
      input.select();
    }

    input.addEventListener("focus", openList);
    input.addEventListener("click", openList);

    input.addEventListener("input", function () {
      input.setCustomValidity("");
      activeIndex = -1;
      render();
    });

    input.addEventListener("keydown", function (event) {
      if (event.key === "ArrowDown") {
        event.preventDefault();
        if (!open) render();
        if (!visible.length) return;
        activeIndex = (activeIndex + 1) % visible.length;
        render();
        return;
      }
      if (event.key === "ArrowUp") {
        event.preventDefault();
        if (!visible.length) return;
        activeIndex = activeIndex <= 0 ? visible.length - 1 : activeIndex - 1;
        render();
        return;
      }
      if (event.key === "Enter") {
        if (!open) return;
        event.preventDefault();
        if (activeIndex >= 0 && visible[activeIndex]) choose(visible[activeIndex]);
        else commitTypedValue();
        hide();
        return;
      }
      if (event.key === "Escape") {
        if (!open) return;
        event.preventDefault();
        syncInput();
        hide();
      }
    });

    input.addEventListener("blur", function () {
      window.setTimeout(function () {
        if (wrap.contains(document.activeElement) || dropdown.contains(document.activeElement)) return;
        commitTypedValue();
        hide();
      }, 120);
    });

    dropdown.addEventListener("mousedown", function (event) {
      var button = event.target.closest("[data-value]");
      if (!button) return;
      event.preventDefault();
      var value = button.getAttribute("data-value");
      var match = options().find(function (option) {
        return option.value === value;
      });
      choose(match);
    });

    select.addEventListener("change", syncInput);
    select.addEventListener("invalid", function (event) {
      event.preventDefault();
      input.focus();
      input.reportValidity();
    });

    var form = select.form;
    if (form) {
      form.addEventListener("submit", function (event) {
        commitTypedValue();
        if (wasRequired && !select.value) {
          event.preventDefault();
          input.setCustomValidity("Select an option from the list.");
          input.reportValidity();
        }
      });
    }

    window.addEventListener("resize", function () {
      if (open) placeDropdown();
    });
    document.addEventListener(
      "scroll",
      function () {
        if (open) placeDropdown();
      },
      true
    );

    syncInput();
  }

  function init(root) {
    var scope = root || document;
    scope.querySelectorAll("select[data-bk-searchable]").forEach(enhance);
  }

  window.BiktalSearchableSelect = { init: init };

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", function () {
      init();
    });
  } else {
    init();
  }
})();
