/**
 * Repair ticket payment — Cash / Whish / Debit splits + debit customer picker.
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

  function parseMoney(raw) {
    const text = String(raw ?? "").trim().replace(/,/g, "");
    if (!text) return 0;
    const n = Number(text);
    return Number.isFinite(n) && n > 0 ? Math.round(n * 100) / 100 : 0;
  }

  function setupCombo(options) {
    const input = options.input;
    const hidden = options.hidden;
    const dropdown = options.dropdown;
    if (!input || !hidden || !dropdown) return null;

    let activeIndex = -1;
    let visible = [];

    function setExpanded(open) {
      input.setAttribute("aria-expanded", open ? "true" : "false");
      dropdown.classList.toggle("d-none", !open);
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

    return { pick, pickById, hide, render };
  }

  function init(config) {
    const quoteEl = document.getElementById("repair-estimated-price");
    const paymentSection = document.getElementById("bk-repair-payment");
    const cashEl = document.getElementById("repair-paid-cash");
    const whishEl = document.getElementById("repair-paid-whish");
    const debitEl = document.getElementById("repair-paid-debit");
    const cashPostedEl = document.getElementById("repair-paid-cash-posted");
    const whishPostedEl = document.getElementById("repair-paid-whish-posted");
    const debitPostedEl = document.getElementById("repair-paid-debit-posted");
    const recordBtn = document.getElementById("bk-repair-record-payment");
    const customerWrap = document.getElementById("bk-repair-pay-customer");
    const pricingForm = document.getElementById("bk-repair-pricing-form");

    const customers = parseJson("bk-repair-customers-json");
    const customerSearch = document.getElementById("bk-repair-customer-search");
    const customerId = document.getElementById("bk-repair-customer-id");
    const customerDd = document.getElementById("bk-repair-customer-dd");
    const addCustomerBtn = document.getElementById("bk-repair-add-customer");
    const addCustomerModalEl = document.getElementById("bk-repair-add-customer-modal");
    const addCustomerForm = document.getElementById("bk-repair-add-customer-form");
    const addCustomerError = document.getElementById("bk-repair-add-customer-error");
    const addCustomerName = document.getElementById("bk-repair-new-cust-name");
    const addCustomerPhone = document.getElementById("bk-repair-new-cust-phone");
    const addCustomerEmail = document.getElementById("bk-repair-new-cust-email");
    const addCustomerSave = document.getElementById("bk-repair-add-customer-save");

    function quoteAmount() {
      return parseMoney(quoteEl?.value);
    }

    function recordedAmount(name) {
      return parseMoney(paymentSection?.getAttribute(name));
    }

    function recordedSplits() {
      return {
        Cash: recordedAmount("data-recorded-cash"),
        Whish: recordedAmount("data-recorded-whish"),
        Debit: recordedAmount("data-recorded-debit"),
      };
    }

    function splits() {
      return {
        Cash: parseMoney(cashEl?.value),
        Whish: parseMoney(whishEl?.value),
        Debit: parseMoney(debitEl?.value),
      };
    }

    function postedTotals() {
      const recorded = recordedSplits();
      const entered = splits();
      return {
        cash: (recorded.Cash + entered.Cash).toFixed(2),
        whish: (recorded.Whish + entered.Whish).toFixed(2),
        debit: (recorded.Debit + entered.Debit).toFixed(2),
      };
    }

    function applyPostedTotals() {
      const totals = postedTotals();
      if (cashPostedEl) cashPostedEl.value = totals.cash;
      if (whishPostedEl) whishPostedEl.value = totals.whish;
      if (debitPostedEl) debitPostedEl.value = totals.debit;
      return totals;
    }

    function setSplit(method, amount) {
      const text = amount > 0 ? amount.toFixed(2) : "";
      if (method === "Cash" && cashEl) cashEl.value = text;
      if (method === "Whish" && whishEl) whishEl.value = text;
      if (method === "Debit" && debitEl) debitEl.value = text;
    }

    function remainingDue() {
      const recordedPaid = recordedAmount("data-recorded-paid");
      const quote = quoteAmount();
      return Math.max(0, Math.round((quote - recordedPaid) * 100) / 100);
    }

    function syncCustomerVisibility() {
      const debit = recordedSplits().Debit + parseMoney(debitEl?.value);
      if (!customerWrap) return;
      customerWrap.classList.toggle("d-none", debit <= 0);
      if (debit <= 0 && customerId) {
        customerId.value = "";
        if (customerSearch) customerSearch.value = "";
      }
    }

    function payFull(method) {
      const due = remainingDue();
      setSplit("Cash", 0);
      setSplit("Whish", 0);
      setSplit("Debit", 0);
      setSplit(method, due);
      syncCustomerVisibility();
      if (method === "Debit") customerSearch?.focus();
    }

    function fillRest(method) {
      const s = splits();
      const others =
        (method === "Cash" ? 0 : s.Cash) +
        (method === "Whish" ? 0 : s.Whish) +
        (method === "Debit" ? 0 : s.Debit);
      const rest = Math.max(0, Math.round((remainingDue() - others) * 100) / 100);
      setSplit(method, rest);
      syncCustomerVisibility();
      if (method === "Debit" && rest > 0) customerSearch?.focus();
    }

    window.BiktalRepairPayment.postedTotals = postedTotals;

    if (cashEl && whishEl && debitEl) {
      document.querySelectorAll("[data-repair-pay-all]").forEach((btn) => {
        btn.addEventListener("click", () => payFull(btn.getAttribute("data-repair-pay-all")));
      });
      document.querySelectorAll("[data-repair-pay-fill]").forEach((btn) => {
        btn.addEventListener("click", () => fillRest(btn.getAttribute("data-repair-pay-fill")));
      });

      debitEl.addEventListener("input", syncCustomerVisibility);
      debitEl.addEventListener("change", syncCustomerVisibility);

      [cashEl, whishEl, debitEl].forEach((input) => {
        input.addEventListener("keydown", (e) => {
          if (e.key !== "Enter" || !recordBtn) return;
          e.preventDefault();
          recordBtn.click();
        });
      });
    }

    const combo = setupCombo({
      input: customerSearch,
      hidden: customerId,
      dropdown: customerDd,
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
            <span class="bk-combo-item-sub">Register them here and keep recording this payment</span>
          </button>`;
      },
      onAction: (action, query) => {
        if (action === "new-customer") openAddCustomer(query);
      },
      onSelect: () => {
        customerSearch?.classList.remove("is-invalid");
      },
    });

    function showAddCustomerError(message) {
      if (!addCustomerError) return;
      addCustomerError.textContent = message || "";
      addCustomerError.classList.toggle("d-none", !message);
    }

    function openAddCustomer(prefill) {
      showAddCustomerError("");
      const query = String(prefill || "").trim();
      const ticketName = String(config?.ticketCustomerName || "").trim();
      const ticketPhone = String(config?.ticketCustomerPhone || "").trim();
      const ticketEmail = String(config?.ticketCustomerEmail || "").trim();

      if (addCustomerName) {
        if (query && !/^\d+$/.test(query) && !query.includes("@")) addCustomerName.value = query;
        else if (!addCustomerName.value) addCustomerName.value = ticketName;
      }
      if (addCustomerPhone) {
        if (/^\d[\d\s+-]*$/.test(query)) addCustomerPhone.value = query;
        else if (!addCustomerPhone.value) addCustomerPhone.value = ticketPhone;
      }
      if (addCustomerEmail) {
        if (query.includes("@")) addCustomerEmail.value = query;
        else if (!addCustomerEmail.value) addCustomerEmail.value = ticketEmail;
      }

      if (!addCustomerModalEl || !window.bootstrap || !bootstrap.Modal) return;
      bootstrap.Modal.getOrCreateInstance(addCustomerModalEl).show();
      addCustomerModalEl.addEventListener(
        "shown.bs.modal",
        () => addCustomerName?.focus(),
        { once: true }
      );
    }

    addCustomerBtn?.addEventListener("click", () => {
      const selected = customerId?.value && customerId.value !== "00000000-0000-0000-0000-000000000000";
      openAddCustomer(selected ? "" : customerSearch?.value);
    });

    addCustomerForm?.addEventListener("submit", async (e) => {
      e.preventDefault();
      const fullName = (addCustomerName?.value || "").trim();
      if (!fullName) {
        showAddCustomerError("Full name is required.");
        addCustomerName?.focus();
        return;
      }

      const token =
        pricingForm?.querySelector('input[name="__RequestVerificationToken"]')?.value || "";
      const payload = new FormData();
      payload.set("FullName", fullName);
      payload.set("Phone", (addCustomerPhone?.value || "").trim());
      payload.set("Email", (addCustomerEmail?.value || "").trim());

      if (addCustomerSave) addCustomerSave.disabled = true;
      showAddCustomerError("");
      try {
        const response = await fetch("/Repairs/CreateCustomer", {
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

    pricingForm?.addEventListener("submit", (e) => {
      const recording = e.submitter === recordBtn || e.submitter?.id === "bk-repair-record-payment";
      if (recording) applyPostedTotals();
      const debit = recordedSplits().Debit + parseMoney(debitEl?.value);
      if (recording && debit > 0.009) {
        const id = customerId?.value || "";
        if (!id || id === "00000000-0000-0000-0000-000000000000") {
          e.preventDefault();
          syncCustomerVisibility();
          customerSearch?.classList.add("is-invalid");
          customerSearch?.focus();
          combo?.render();
        }
      }
    });

    if (customerId?.value && customerId.value !== "00000000-0000-0000-0000-000000000000") {
      combo?.pickById(customerId.value);
    }

    syncCustomerVisibility();
  }

  window.BiktalRepairPayment = {
    init,
    postedTotals: () => ({ cash: "", whish: "", debit: "" }),
  };
})();
