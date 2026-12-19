/**
 * Return entry — searchable products, barcode scan, type-specific fields.
 */
(function () {
  "use strict";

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
          }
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
      if (btn) pickById(btn.getAttribute("data-id"));
    });

    document.addEventListener("click", (e) => {
      if (!input.contains(e.target) && !dropdown.contains(e.target)) hide();
    });

    return { pick, pickById, hide, render, input, hidden };
  }

  function initProductPicker() {
    const input = document.getElementById("bk-return-product-search");
    const hidden = document.getElementById("bk-return-product-id");
    const dropdown = document.getElementById("bk-return-product-dd");
    const form = document.getElementById("bk-create-return-form");
    if (!input || !hidden || !dropdown) return;

    const products = parseJson("bk-return-products-json");
    const picked = document.getElementById("bk-return-product-picked");
    const unitCost = document.getElementById("bk-return-unit-cost");

    function setPickedLabel(product) {
      if (!picked) return;
      if (!product) {
        picked.textContent = "No product selected yet.";
        return;
      }
      const onHand = Number.isFinite(Number(product.stock)) ? Number(product.stock) : 0;
      picked.textContent = `Selected: ${product.name} · ${onHand} on hand`;
    }

    const qtyInput = document.getElementById("bk-return-qty");
    const refundInput = document.getElementById("bk-return-refund");

    function applyProduct(product) {
      setPickedLabel(product);
      if (!product) return;
      if (unitCost && Number(product.cost) > 0) {
        unitCost.value = Number(product.cost).toFixed(2);
      }
      const remaining = Number(product.remaining);
      if (qtyInput && Number.isFinite(remaining) && remaining > 0) {
        qtyInput.max = String(remaining);
        const qty = parseInt(qtyInput.value || "1", 10);
        if (!Number.isInteger(qty) || qty < 1) qtyInput.value = "1";
        else if (qty > remaining) qtyInput.value = String(remaining);
      }
      if (refundInput && Number(product.price) > 0) {
        const qty = parseInt(qtyInput?.value || "1", 10) || 1;
        refundInput.value = (Number(product.price) * qty).toFixed(2);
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

    const combo = setupCombo({
      input,
      hidden,
      dropdown,
      items: () => products,
      emptyText: "No products match",
      title: (p) => p.name,
      subtitle: (p) =>
        [
          p.sku,
          p.barcode,
          Number.isFinite(Number(p.remaining)) ? `${p.remaining} left to return` : null,
          Number.isFinite(Number(p.stock)) ? `${p.stock} on hand` : null,
        ]
          .filter(Boolean)
          .join(" · "),
      inputValue: (p) => `${p.name} (${p.sku})`,
      filter: (query) =>
        products
          .filter((p) => tokenMatch(`${p.name} ${p.sku} ${p.barcode || ""}`, query))
          .slice(0, 12),
      findExact: findExactProduct,
      onSelect: applyProduct,
      onClear: () => setPickedLabel(null),
    });

    if (hidden.value) {
      const current = products.find((p) => String(p.id) === String(hidden.value));
      if (current) applyProduct(current);
    }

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

    const saleList = document.getElementById("bk-return-sale-products");
    saleList?.addEventListener("click", (e) => {
      const btn = e.target.closest(".bk-return-sale-product");
      if (!btn || btn.disabled) return;
      hidden.value = btn.getAttribute("data-id") || "";
      input.value = `${btn.getAttribute("data-name") || ""} (${btn.getAttribute("data-sku") || ""})`;
      saleList.querySelectorAll(".bk-return-sale-product").forEach((el) => {
        el.classList.toggle("is-selected", el === btn);
      });
      applyProduct({
        id: hidden.value,
        name: btn.getAttribute("data-name"),
        sku: btn.getAttribute("data-sku"),
        cost: btn.getAttribute("data-cost"),
        price: btn.getAttribute("data-price"),
        remaining: btn.getAttribute("data-remaining"),
        stock: btn.getAttribute("data-stock"),
      });
    });

    qtyInput?.addEventListener("input", () => {
      const selected = products.find((p) => String(p.id) === String(hidden.value));
      if (selected) applyProduct(selected);
    });

    const modal = document.getElementById("bk-create-return-modal");
    if (modal) {
      modal.addEventListener("shown.bs.modal", () => {
        const firstSaleProduct = saleList?.querySelector(".bk-return-sale-product:not([disabled])");
        if (firstSaleProduct && !hidden.value) {
          firstSaleProduct.focus();
          return;
        }
        if (!input.disabled && !saleList) {
          input.focus();
          input.select();
        }
      });
    }
  }

  function initTypeFields() {
    const typeSel = document.getElementById("Form_Type") || document.querySelector("#bk-create-return-form input[name='Form.Type']");
    const refund = document.getElementById("bk-mov-refund-wrap");
    const refWrap = document.getElementById("bk-mov-ref-wrap");
    const refLabel = document.getElementById("bk-mov-ref-label");
    const refInput = document.getElementById("bk-mov-ref-input");
    if (!typeSel) return;

    const customerReturn = typeSel.getAttribute("data-customer-return");
    const supplierReturn = typeSel.getAttribute("data-supplier-return");

    function isCustomerReturn(value) {
      return value === customerReturn || value === "CustomerReturn";
    }

    function isSupplierReturn(value) {
      return value === supplierReturn || value === "SupplierReturn";
    }

    function sync() {
      const v = typeSel.value;
      const customer = isCustomerReturn(v);
      const supplier = isSupplierReturn(v);
      refund?.classList.toggle("d-none", !customer);
      refWrap?.classList.toggle("d-none", !(customer || supplier));
      if (customer) {
        if (refLabel) refLabel.textContent = "Sale number";
        if (refInput) refInput.placeholder = "Original sale #";
      } else if (supplier) {
        if (refLabel) refLabel.textContent = "PO number";
        if (refInput) refInput.placeholder = "PO-…";
      }
    }

    typeSel.addEventListener("change", sync);
    sync();
  }

  document.addEventListener("DOMContentLoaded", () => {
    initProductPicker();
    initTypeFields();
  });
})();
