/**
 * New debit — searchable customer picker.
 */
(function () {
  function parseJson(id) {
    const el = document.getElementById(id);
    if (!el) return [];
    try {
      const data = JSON.parse(el.textContent || "[]");
      return Array.isArray(data) ? data : [];
    } catch {
      return [];
    }
  }

  function escapeHtml(value) {
    return String(value ?? "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function normalize(value) {
    return String(value ?? "").trim().toLowerCase();
  }

  function tokenMatch(haystack, query) {
    const tokens = normalize(query).split(/\s+/).filter(Boolean);
    if (!tokens.length) return true;
    const hay = normalize(haystack);
    return tokens.every((t) => hay.includes(t));
  }

  function setupCombo(options) {
    const input = options.input;
    const hidden = options.hidden;
    const dropdown = options.dropdown;
    if (!input || !hidden || !dropdown) return null;

    let activeIndex = -1;
    let visible = [];

    function placeDropdown() {
      if (!dropdown.closest(".modal")) {
        dropdown.classList.remove("is-fixed");
        dropdown.style.left = "";
        dropdown.style.top = "";
        dropdown.style.width = "";
        return;
      }

      const rect = input.getBoundingClientRect();
      dropdown.classList.add("is-fixed");
      dropdown.style.left = `${rect.left}px`;
      dropdown.style.top = `${rect.bottom + 4}px`;
      dropdown.style.width = `${rect.width}px`;
    }

    function setExpanded(open) {
      input.setAttribute("aria-expanded", open ? "true" : "false");
      dropdown.classList.toggle("d-none", !open);
      if (open) placeDropdown();
    }

    function hide() {
      setExpanded(false);
      activeIndex = -1;
    }

    function render() {
      visible = options.filter(input.value);
      const extra = typeof options.extraAction === "function" ? options.extraAction(input.value) : "";
      if (!visible.length) {
        dropdown.innerHTML =
          `<div class="bk-combo-empty">${escapeHtml(options.emptyText || "No matches")}</div>` + extra;
        setExpanded(true);
        activeIndex = -1;
        return;
      }

      dropdown.innerHTML =
        visible
          .map((item, i) => {
            const selected = String(hidden.value || "") === String(item.id);
            return `<button type="button" class="bk-combo-item${i === activeIndex ? " is-active" : ""}${selected ? " is-selected" : ""}" role="option" data-id="${escapeHtml(item.id)}">
            <span class="bk-combo-item-title">${escapeHtml(options.title(item))}</span>
            <span class="bk-combo-item-sub">${escapeHtml(options.subtitle(item))}</span>
          </button>`;
          })
          .join("") + extra;
      setExpanded(true);
    }

    function pick(item) {
      if (!item) return;
      hidden.value = item.id;
      input.value = options.inputValue(item);
      hide();
      if (typeof options.onSelect === "function") options.onSelect(item);
    }

    function pickById(id) {
      const item = options.items().find((x) => String(x.id) === String(id));
      if (item) pick(item);
    }

    input.addEventListener("focus", () => render());
    input.addEventListener("input", () => {
      hidden.value = "";
      if (typeof options.onClear === "function") options.onClear();
      render();
    });

    input.addEventListener("keydown", (e) => {
      if (e.key === "ArrowDown") {
        e.preventDefault();
        if (dropdown.classList.contains("d-none")) render();
        if (!visible.length) return;
        activeIndex = (activeIndex + 1) % visible.length;
        render();
        return;
      }
      if (e.key === "ArrowUp") {
        e.preventDefault();
        if (!visible.length) return;
        activeIndex = activeIndex <= 0 ? visible.length - 1 : activeIndex - 1;
        render();
        return;
      }
      if (e.key === "Enter") {
        if (hidden.value) {
          hide();
          return;
        }
        if (!dropdown.classList.contains("d-none") || input.value.trim()) {
          e.preventDefault();
          if (activeIndex >= 0 && visible[activeIndex]) {
            pick(visible[activeIndex]);
            return;
          }
          if (visible.length === 1) pick(visible[0]);
        }
        return;
      }
      if (e.key === "Escape") hide();
    });

    dropdown.addEventListener("mousedown", (e) => e.preventDefault());
    dropdown.addEventListener("click", (e) => {
      const actionBtn = e.target.closest("[data-combo-action]");
      if (actionBtn && typeof options.onAction === "function") {
        hide();
        options.onAction(actionBtn.getAttribute("data-combo-action"), input.value);
        return;
      }
      const btn = e.target.closest("[data-id]");
      if (btn) pickById(btn.getAttribute("data-id"));
    });

    document.addEventListener("click", (e) => {
      if (!input.contains(e.target) && !dropdown.contains(e.target)) hide();
    });

    window.addEventListener("resize", () => {
      if (!dropdown.classList.contains("d-none")) placeDropdown();
    });
    input.closest(".modal")?.querySelector(".modal-body")?.addEventListener("scroll", () => {
      if (!dropdown.classList.contains("d-none")) placeDropdown();
    });

    return { pick, pickById, hide, render };
  }

  function init() {
    const form = document.getElementById("bk-new-debit-form");
    const input = document.getElementById("bk-debit-customer-search");
    const hidden = document.getElementById("bk-debit-customer-id");
    const dropdown = document.getElementById("bk-debit-customer-dd");
    const totalEl = document.getElementById("bk-debit-total");
    if (!form || !input || !hidden || !dropdown) return;

    const customers = parseJson("bk-debit-customers-json");
    const addCustomerBtn = document.getElementById("bk-debit-add-customer");
    const addCustomerModalEl = document.getElementById("bk-debit-add-customer-modal");
    const addCustomerForm = document.getElementById("bk-debit-add-customer-form");
    const addCustomerError = document.getElementById("bk-debit-add-customer-error");
    const addCustomerName = document.getElementById("bk-debit-new-cust-name");
    const addCustomerPhone = document.getElementById("bk-debit-new-cust-phone");
    const addCustomerEmail = document.getElementById("bk-debit-new-cust-email");
    const addCustomerSave = document.getElementById("bk-debit-add-customer-save");

    const combo = setupCombo({
      input,
      hidden,
      dropdown,
      items: () => customers,
      emptyText: "No customers match",
      title: (c) => c.name,
      subtitle: (c) => [c.phone, c.email].filter(Boolean).join(" · ") || "Customer",
      inputValue: (c) => c.label || c.name,
      filter: (query) =>
        customers
          .filter((c) => tokenMatch(`${c.name} ${c.phone || ""} ${c.email || ""}`, query))
          .slice(0, 12),
      extraAction: (query) => {
        const q = String(query || "").trim();
        const label = q ? `Add “${q}” as a new customer` : "Add a new customer";
        return `<button type="button" class="bk-combo-item bk-combo-item-action" data-combo-action="new-customer">
            <span class="bk-combo-item-title">${escapeHtml(label)}</span>
            <span class="bk-combo-item-sub">Register them here and keep creating this debit</span>
          </button>`;
      },
      onAction: (action, query) => {
        if (action === "new-customer") openAddCustomer(query);
      },
      onSelect: () => {
        input.classList.remove("is-invalid");
      },
    });

    function showAddCustomerError(message) {
      if (!addCustomerError) return;
      addCustomerError.textContent = message || "";
      addCustomerError.classList.toggle("d-none", !message);
    }

    function debitModal() {
      const el = document.getElementById("bk-new-debit-modal");
      return el && window.bootstrap && bootstrap.Modal ? bootstrap.Modal.getOrCreateInstance(el) : null;
    }

    function openAddCustomer(prefill) {
      showAddCustomerError("");
      const query = String(prefill || "").trim();
      if (addCustomerName) addCustomerName.value = query && !/^\d+$/.test(query) && !query.includes("@") ? query : "";
      if (addCustomerPhone) addCustomerPhone.value = /^\d[\d\s+-]*$/.test(query) ? query : "";
      if (addCustomerEmail) addCustomerEmail.value = query.includes("@") ? query : "";
      if (!addCustomerModalEl || !window.bootstrap || !bootstrap.Modal) return;

      const debitEl = document.getElementById("bk-new-debit-modal");
      const showAdd = () => {
        bootstrap.Modal.getOrCreateInstance(addCustomerModalEl).show();
        addCustomerModalEl.addEventListener(
          "shown.bs.modal",
          () => addCustomerName?.focus(),
          { once: true }
        );
      };

      if (debitEl?.classList.contains("show")) {
        debitEl.addEventListener("hidden.bs.modal", showAdd, { once: true });
        debitModal()?.hide();
        return;
      }

      showAdd();
    }

    addCustomerModalEl?.addEventListener("hidden.bs.modal", () => {
      debitModal()?.show();
    });

    addCustomerBtn?.addEventListener("click", () => {
      const selected = hidden.value && hidden.value !== "00000000-0000-0000-0000-000000000000";
      openAddCustomer(selected ? "" : input.value);
    });

    addCustomerForm?.addEventListener("submit", async (e) => {
      e.preventDefault();
      const fullName = (addCustomerName?.value || "").trim();
      if (!fullName) {
        showAddCustomerError("Full name is required.");
        addCustomerName?.focus();
        return;
      }

      const token = form.querySelector('input[name="__RequestVerificationToken"]')?.value || "";
      const payload = new FormData();
      payload.set("FullName", fullName);
      payload.set("Phone", (addCustomerPhone?.value || "").trim());
      payload.set("Email", (addCustomerEmail?.value || "").trim());

      if (addCustomerSave) addCustomerSave.disabled = true;
      showAddCustomerError("");
      try {
        const response = await fetch("/Installments/CreateCustomer", {
          method: "POST",
          headers: { RequestVerificationToken: token },
          body: payload,
        });
        const data = await response.json();
        if (!data?.ok || !data.customer) {
          showAddCustomerError(data?.error || "Could not save customer.");
          return;
        }

        customers.push(data.customer);

        if (addCustomerModalEl && window.bootstrap && bootstrap.Modal) {
          bootstrap.Modal.getOrCreateInstance(addCustomerModalEl).hide();
        }
        combo?.pickById(data.customer.id);
      } catch {
        showAddCustomerError("Could not save customer.");
      } finally {
        if (addCustomerSave) addCustomerSave.disabled = false;
      }
    });

    form.addEventListener("submit", (e) => {
      if (!hidden.value || hidden.value === "00000000-0000-0000-0000-000000000000") {
        e.preventDefault();
        input.focus();
        combo?.render();
        input.classList.add("is-invalid");
        return;
      }

      const total = Number(totalEl?.value || 0);
      if (!(total > 0)) {
        e.preventDefault();
        totalEl?.focus();
        totalEl?.classList.add("is-invalid");
      }
    });

    totalEl?.addEventListener("input", () => totalEl.classList.remove("is-invalid"));

    if (hidden.value && hidden.value !== "00000000-0000-0000-0000-000000000000") {
      combo?.pickById(hidden.value);
    }
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", init);
  } else {
    init();
  }
})();
