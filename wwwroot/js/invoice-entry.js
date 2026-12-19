/**
 * Invoice entry — searchable suppliers/products, barcode scan, live line totals.
 */
(function () {
  const money = new Intl.NumberFormat("en-US", { style: "currency", currency: "USD" });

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
      if (!visible.length) {
        dropdown.innerHTML = `<div class="bk-combo-empty">${escapeHtml(options.emptyText || "No matches")}</div>`;
        if (typeof options.extraEmpty === "function") {
          const extra = options.extraEmpty(input.value);
          if (extra) dropdown.innerHTML += extra;
        }
        setExpanded(true);
        activeIndex = -1;
        return;
      }

      dropdown.innerHTML = visible
        .map((item, i) => {
          const selected = String(hidden.value || "") === String(item.id);
          return `<button type="button" class="bk-combo-item${i === activeIndex ? " is-active" : ""}${selected ? " is-selected" : ""}" role="option" data-id="${escapeHtml(item.id)}">
            <span class="bk-combo-item-title">${escapeHtml(options.title(item))}</span>
            <span class="bk-combo-item-sub">${escapeHtml(options.subtitle(item))}</span>
          </button>`;
        })
        .join("");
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

    input.addEventListener("focus", () => {
      render();
    });

    input.addEventListener("input", () => {
      hidden.value = "";
      if (typeof options.onClear === "function") options.onClear();
      const exact = typeof options.findExact === "function" ? options.findExact(input.value) : null;
      if (exact) {
        pick(exact);
        return;
      }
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
          const exact = typeof options.findExact === "function" ? options.findExact(input.value) : null;
          if (exact) {
            pick(exact);
            return;
          }
          if (activeIndex >= 0 && visible[activeIndex]) {
            pick(visible[activeIndex]);
            return;
          }
          if (visible.length === 1) {
            pick(visible[0]);
            return;
          }
          if (typeof options.onEnterMiss === "function") options.onEnterMiss(input.value);
        }
        return;
      }
      if (e.key === "Escape") {
        hide();
      }
    });

    dropdown.addEventListener("mousedown", (e) => e.preventDefault());
    dropdown.addEventListener("click", (e) => {
      const btn = e.target.closest("[data-id]");
      if (btn) {
        pickById(btn.getAttribute("data-id"));
        return;
      }
      const extra = e.target.closest("[data-combo-action]");
      if (extra && typeof options.onAction === "function") {
        options.onAction(extra.getAttribute("data-combo-action"), input.value);
      }
    });

    document.addEventListener("click", (e) => {
      if (!input.contains(e.target) && !dropdown.contains(e.target)) hide();
    });

    return { pick, pickById, hide, render, input, hidden };
  }

  function initSupplierPicker() {
    const input = document.getElementById("bk-po-supplier-search");
    const hidden = document.getElementById("bk-po-supplier-id");
    const dropdown = document.getElementById("bk-po-supplier-dd");
    const form = document.getElementById("bk-create-po-form");
    if (!input || !hidden || !dropdown) return;

    const suppliers = parseJson("bk-po-suppliers-json");
    const combo = setupCombo({
      input,
      hidden,
      dropdown,
      items: () => suppliers,
      emptyText: "No suppliers match",
      title: (s) => s.name,
      subtitle: (s) => s.code || "Directory supplier",
      inputValue: (s) => (s.code ? `${s.name} (${s.code})` : s.name),
      filter: (query) =>
        suppliers.filter((s) => tokenMatch(`${s.name} ${s.code || ""}`, query)).slice(0, 12),
      findExact: (query) => {
        const q = normalize(query);
        if (!q) return null;
        return (
          suppliers.find((s) => normalize(s.name) === q || normalize(s.code) === q) || null
        );
      },
    });

    if (form) {
      form.addEventListener("submit", (e) => {
        if (!hidden.value) {
          e.preventDefault();
          input.focus();
          combo?.render();
          input.classList.add("is-invalid");
        } else {
          input.classList.remove("is-invalid");
        }
      });
    }

    const modal = document.getElementById("bk-create-po-modal");
    if (modal) {
      modal.addEventListener("shown.bs.modal", () => {
        if (!input.disabled) input.focus();
      });
    }
  }

  function initProductPicker() {
    const input = document.getElementById("bk-po-product-search");
    const hidden = document.getElementById("bk-po-product-id");
    const dropdown = document.getElementById("bk-po-product-dd");
    if (!input || !hidden || !dropdown) return;

    let products = parseJson("bk-po-products-json");
    const picked = document.getElementById("bk-po-product-picked");
    const unitCost = document.getElementById("NewLine_UnitCost");
    const existingWrap = document.getElementById("bk-po-existing-product");
    const newWrap = document.getElementById("bk-po-new-product");
    const addSubmit = document.getElementById("bk-po-add-line-submit");
    const qtyCost = document.getElementById("bk-po-line-qty-cost");
    const showNewBtn = document.getElementById("bk-po-show-new-product");
    const hideNewBtn = document.getElementById("bk-po-hide-new-product");
    const saveNewBtn = document.getElementById("bk-po-save-new-product");
    const newError = document.getElementById("bk-po-new-product-error");
    const addForm = document.getElementById("bk-add-po-line-form");
    const tokenInput = document.querySelector("#bk-po-ajax-form input[name='__RequestVerificationToken']");
    const poId = document.getElementById("bk-po-id")?.value;
    const createUrl = document.getElementById("bk-po-create-product-url")?.value;

    function setPickedLabel(product) {
      if (!picked) return;
      picked.textContent = product ? `Selected: ${product.name}` : "No product selected yet.";
    }

    function applyProduct(product) {
      setPickedLabel(product);
      if (unitCost && product && (!unitCost.value || Number(unitCost.value) <= 0) && Number(product.cost) > 0) {
        unitCost.value = Number(product.cost).toFixed(2);
      }
    }

    function findExactProduct(query) {
      const q = normalize(query);
      if (!q) return null;
      return (
        products.find((p) => normalize(p.barcode) === q) ||
        products.find((p) => normalize(p.sku) === q) ||
        null
      );
    }

    function showNewProduct(prefillBarcode) {
      existingWrap?.classList.add("d-none");
      newWrap?.classList.remove("d-none");
      qtyCost?.classList.add("d-none");
      addSubmit?.classList.add("d-none");
      combo?.hide();
      const barcodeField = document.getElementById("bk-po-new-barcode");
      const skuField = document.getElementById("bk-po-new-sku");
      const costField = document.getElementById("bk-po-new-cost");
      const query = (prefillBarcode || input.value || "").trim();
      if (barcodeField && query && !barcodeField.value) barcodeField.value = query;
      if (skuField && query && !skuField.value) skuField.value = query;
      if (costField && unitCost && unitCost.value && !costField.value) costField.value = unitCost.value;
      (document.getElementById("bk-po-new-name") || skuField)?.focus();
    }

    function hideNewProduct() {
      newWrap?.classList.add("d-none");
      existingWrap?.classList.remove("d-none");
      qtyCost?.classList.remove("d-none");
      addSubmit?.classList.remove("d-none");
      input.focus();
    }

    const combo = setupCombo({
      input,
      hidden,
      dropdown,
      items: () => products,
      emptyText: "No products match",
      extraEmpty: (query) => {
        const q = String(query || "").trim();
        if (!q) return "";
        return `<button type="button" class="bk-combo-item bk-combo-item-action" data-combo-action="new-product">
          <span class="bk-combo-item-title">Add “${escapeHtml(q)}” as a new product</span>
          <span class="bk-combo-item-sub">Create it in the catalog and keep entering this invoice</span>
        </button>`;
      },
      title: (p) => p.name,
      subtitle: (p) => [p.sku, p.barcode].filter(Boolean).join(" · "),
      inputValue: (p) => `${p.name} (${p.sku})`,
      filter: (query) =>
        products
          .filter((p) => tokenMatch(`${p.name} ${p.sku} ${p.barcode || ""}`, query))
          .slice(0, 12),
      findExact: findExactProduct,
      onSelect: applyProduct,
      onClear: () => setPickedLabel(null),
      onEnterMiss: (query) => {
        if (String(query || "").trim()) showNewProduct(query);
      },
      onAction: (action, query) => {
        if (action === "new-product") showNewProduct(query);
      },
    });

    if (hidden.value) {
      const current = products.find((p) => String(p.id) === String(hidden.value));
      if (current) applyProduct(current);
    }

    showNewBtn?.addEventListener("click", () => showNewProduct(""));
    hideNewBtn?.addEventListener("click", hideNewProduct);

    addForm?.addEventListener("submit", (e) => {
      if (!hidden.value) {
        e.preventDefault();
        input.focus();
        combo?.render();
        input.classList.add("is-invalid");
      }
    });

    saveNewBtn?.addEventListener("click", async () => {
      if (!createUrl || !poId || !tokenInput) return;
      newError?.classList.add("d-none");
      const body = new URLSearchParams();
      body.set("__RequestVerificationToken", tokenInput.value);
      body.set("purchaseOrderId", poId);
      body.set("NewProduct.Sku", document.getElementById("bk-po-new-sku")?.value || "");
      body.set("NewProduct.Name", document.getElementById("bk-po-new-name")?.value || "");
      body.set("NewProduct.Barcode", document.getElementById("bk-po-new-barcode")?.value || "");
      body.set("NewProduct.Category", document.getElementById("bk-po-new-category")?.value || "");
      body.set("NewProduct.BrandId", document.getElementById("bk-po-new-brand")?.value || "");
      body.set("NewProduct.Cost", document.getElementById("bk-po-new-cost")?.value || "0");
      body.set("NewProduct.Price", document.getElementById("bk-po-new-price")?.value || "0");

      saveNewBtn.disabled = true;
      try {
        const res = await fetch(createUrl, {
          method: "POST",
          headers: {
            "X-Requested-With": "XMLHttpRequest",
            Accept: "application/json",
          },
          body,
        });
        const data = await res.json();
        if (!data.ok) {
          if (newError) {
            newError.textContent = data.error || "Could not add the product.";
            newError.classList.remove("d-none");
          }
          return;
        }
        const product = {
          id: data.product.id,
          sku: data.product.sku,
          name: data.product.name,
          barcode: data.product.barcode,
          cost: data.product.cost,
        };
        products = products.concat([product]);
        hideNewProduct();
        combo.pickById(product.id);
        applyProduct(product);
      } catch {
        if (newError) {
          newError.textContent = "Could not add the product. Try again.";
          newError.classList.remove("d-none");
        }
      } finally {
        saveNewBtn.disabled = false;
      }
    });

    const modal = document.getElementById("bk-add-po-line-modal");
    if (modal) {
      modal.addEventListener("shown.bs.modal", () => {
        if (newWrap && !newWrap.classList.contains("d-none")) return;
        input.focus();
        input.select();
      });
    }
  }

  function initLiveLines() {
    const rows = Array.from(document.querySelectorAll(".bk-po-line-row"));
    if (!rows.length) return;

    const totalEls = [
      document.getElementById("bk-po-order-total"),
      document.getElementById("bk-po-order-total-foot"),
    ].filter(Boolean);
    const statusEl = document.getElementById("bk-po-save-status");
    const tokenInput = document.querySelector("#bk-po-ajax-form input[name='__RequestVerificationToken']");
    const updateUrl = document.getElementById("bk-po-update-line-url")?.value;
    const timers = new Map();
    const pending = new Set();
    const inflight = new Map();

    function parseNum(value) {
      const n = Number(value);
      return Number.isFinite(n) ? n : 0;
    }

    function lineTotal(row) {
      const qty = parseNum(row.querySelector("[data-po-qty]")?.value);
      const cost = parseNum(row.querySelector("[data-po-cost]")?.value);
      return qty * cost;
    }

    function refreshTotals() {
      let sum = 0;
      rows.forEach((row) => {
        const total = lineTotal(row);
        sum += total;
        const cell = row.querySelector(".bk-po-line-total");
        if (cell) cell.textContent = money.format(total);
      });
      totalEls.forEach((el) => {
        el.textContent = money.format(sum);
      });
    }

    function setStatus(text, kind) {
      if (!statusEl) return;
      statusEl.textContent = text || "";
      statusEl.classList.toggle("text-danger", kind === "error");
      statusEl.classList.toggle("text-muted", kind !== "error");
    }

    async function persist(row) {
      if (!updateUrl || !tokenInput) return false;
      const lineId = row.getAttribute("data-line-id");
      const qty = parseInt(row.querySelector("[data-po-qty]")?.value || "", 10);
      const cost = parseNum(row.querySelector("[data-po-cost]")?.value);
      if (!lineId || !Number.isInteger(qty) || qty < 1 || cost < 0.01) {
        setStatus("Quantity and cost must be valid before they can be saved.", "error");
        return false;
      }

      pending.add(lineId);
      setStatus("Saving…");
      const body = new URLSearchParams();
      body.set("__RequestVerificationToken", tokenInput.value);
      body.set("lineId", lineId);
      body.set("quantityOrdered", String(qty));
      body.set("unitCost", String(cost));

      const work = (async () => {
        try {
          const res = await fetch(updateUrl, {
            method: "POST",
            headers: {
              "X-Requested-With": "XMLHttpRequest",
              Accept: "application/json",
            },
            body,
          });
          const data = await res.json();
          if (!data.ok) {
            setStatus(data.error || "Could not save this line.", "error");
            return false;
          }
          setStatus("Saved");
          return true;
        } catch {
          setStatus("Could not save this line. Check the quantity and cost.", "error");
          return false;
        }
      })();

      inflight.set(lineId, work);
      try {
        return await work;
      } finally {
        inflight.delete(lineId);
        pending.delete(lineId);
      }
    }

    function schedule(row) {
      refreshTotals();
      const lineId = row.getAttribute("data-line-id");
      clearTimeout(timers.get(lineId));
      timers.set(
        lineId,
        setTimeout(() => {
          persist(row);
        }, 350)
      );
    }

    async function flushSaves() {
      rows.forEach((row) => {
        const lineId = row.getAttribute("data-line-id");
        if (timers.has(lineId)) {
          clearTimeout(timers.get(lineId));
          timers.delete(lineId);
        }
      });
      const results = await Promise.all(rows.map((row) => persist(row)));
      return results.every(Boolean);
    }

    rows.forEach((row) => {
      row.querySelector("[data-po-qty]")?.addEventListener("input", () => schedule(row));
      row.querySelector("[data-po-cost]")?.addEventListener("input", () => schedule(row));
      row.querySelector("[data-po-qty]")?.addEventListener("change", () => persist(row));
      row.querySelector("[data-po-cost]")?.addEventListener("change", () => persist(row));
    });

    const acceptForm = document.querySelector("form[action*='AcceptInvoice']");
    acceptForm?.addEventListener("submit", async (e) => {
      if (acceptForm.dataset.bkFlushed === "1") return;
      e.preventDefault();
      const invalid = rows.some((row) => {
        const qty = parseInt(row.querySelector("[data-po-qty]")?.value || "", 10);
        const cost = parseNum(row.querySelector("[data-po-cost]")?.value);
        return !Number.isInteger(qty) || qty < 1 || cost < 0.01;
      });
      if (invalid) {
        setStatus("Fix quantity and cost before accepting.", "error");
        return;
      }
      const ok = await flushSaves();
      if (!ok) return;
      acceptForm.dataset.bkFlushed = "1";
      acceptForm.submit();
    });
  }

  document.addEventListener("DOMContentLoaded", () => {
    initSupplierPicker();
    initProductPicker();
    initLiveLines();
  });
})();
