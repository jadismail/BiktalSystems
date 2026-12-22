/**
 * Repair ticket parts — search inventory items in the Repair Parts category.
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

  function formatMoney(n) {
    return (Number(n) || 0).toLocaleString("en-US", {
      style: "currency",
      currency: "USD",
    });
  }

  function submitForm(form) {
    if (!form) return;
    form.submit();
  }

  function init() {
    const input = document.getElementById("bk-repair-part-search");
    const dropdown = document.getElementById("bk-repair-part-dd");
    const addForm = document.getElementById("bk-repair-add-part-form");
    const addId = document.getElementById("bk-repair-add-part-id");
    const qtyForm = document.getElementById("bk-repair-part-qty-form");
    const qtyLine = document.getElementById("bk-repair-part-qty-line");
    const qtyValue = document.getElementById("bk-repair-part-qty-value");
    const removeForm = document.getElementById("bk-repair-remove-part-form");
    const removeLine = document.getElementById("bk-repair-remove-part-line");

    document.querySelectorAll("[data-repair-part-qty]").forEach((btn) => {
      btn.addEventListener("click", () => {
        if (!qtyForm || !qtyLine || !qtyValue) return;
        qtyLine.value = btn.getAttribute("data-line-id") || "";
        qtyValue.value = btn.getAttribute("data-quantity") || "";
        submitForm(qtyForm);
      });
    });

    document.querySelectorAll("[data-repair-part-remove]").forEach((btn) => {
      btn.addEventListener("click", () => {
        if (!removeForm || !removeLine) return;
        removeLine.value = btn.getAttribute("data-line-id") || "";
        submitForm(removeForm);
      });
    });

    if (!input || !dropdown || !addForm || !addId) return;

    const catalog = parseJson("bk-repair-parts-json");
    const selectedIds = new Set(parseJson("bk-repair-selected-parts-json").map(String));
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

    function matches(part, query) {
      return tokenMatch(`${part.name} ${part.sku} ${part.barcode || ""}`, query);
    }

    function render() {
      const query = input.value;
      visible = catalog.filter((part) => matches(part, query)).slice(0, 12);
      if (!catalog.length) {
        dropdown.innerHTML =
          `<div class="bk-combo-empty">No Repair Parts in inventory. Add products to the Repair Parts category first.</div>`;
        setExpanded(true);
        activeIndex = -1;
        return;
      }
      if (!visible.length) {
        dropdown.innerHTML = `<div class="bk-combo-empty">No Repair Parts match</div>`;
        setExpanded(true);
        activeIndex = -1;
        return;
      }

      dropdown.innerHTML = visible
        .map((part, i) => {
          const stockOk = Number(part.stock) > 0;
          const already = selectedIds.has(String(part.id));
          const stockLabel = stockOk ? `${part.stock} on hand` : "Out of stock";
          const extra = already ? " · already on ticket" : "";
          return `<button type="button" class="bk-combo-item${i === activeIndex ? " is-active" : ""}" role="option" data-id="${escapeHtml(part.id)}" ${
            stockOk ? "" : "disabled"
          }>
            <span class="bk-combo-item-title">${escapeHtml(part.name)}</span>
            <span class="bk-combo-item-sub">${escapeHtml(part.sku)} · ${formatMoney(part.price)} · ${escapeHtml(stockLabel)}${extra}</span>
          </button>`;
        })
        .join("");
      setExpanded(true);
    }

    function pick(part) {
      if (!part || Number(part.stock) <= 0) return;
      addId.value = part.id;
      hide();
      submitForm(addForm);
    }

    function pickById(id) {
      const part = catalog.find((x) => String(x.id) === String(id));
      if (part) pick(part);
    }

    function exactMatch(query) {
      const raw = normalize(query);
      if (!raw) return null;
      return (
        catalog.find((p) => normalize(p.barcode) === raw || normalize(p.sku) === raw) || null
      );
    }

    input.addEventListener("focus", () => render());
    input.addEventListener("input", () => render());
    input.addEventListener("keydown", (e) => {
      if (e.key === "ArrowDown") {
        e.preventDefault();
        if (dropdown.classList.contains("d-none")) render();
        const enabled = visible.filter((p) => Number(p.stock) > 0);
        if (!enabled.length) return;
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
        e.preventDefault();
        const exact = exactMatch(input.value);
        if (exact) {
          pick(exact);
          return;
        }
        if (activeIndex >= 0 && visible[activeIndex]) {
          pick(visible[activeIndex]);
          return;
        }
        const inStock = visible.filter((p) => Number(p.stock) > 0);
        if (inStock.length === 1) pick(inStock[0]);
        return;
      }
      if (e.key === "Escape") hide();
    });

    dropdown.addEventListener("mousedown", (e) => e.preventDefault());
    dropdown.addEventListener("click", (e) => {
      const btn = e.target.closest("[data-id]");
      if (btn && !btn.disabled) pickById(btn.getAttribute("data-id"));
    });

    document.addEventListener("click", (e) => {
      if (!input.contains(e.target) && !dropdown.contains(e.target)) hide();
    });
  }

  window.BiktalRepairParts = { init };
})();
