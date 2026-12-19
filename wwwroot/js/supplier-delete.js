/**
 * Supplier directory — centered delete confirmation.
 */
(function () {
  function ensureModal() {
    let modal = document.getElementById("bk-delete-supplier-modal");
    if (modal) return modal;

    modal = document.createElement("div");
    modal.className = "modal fade";
    modal.id = "bk-delete-supplier-modal";
    modal.tabIndex = -1;
    modal.setAttribute("aria-labelledby", "bk-delete-supplier-title");
    modal.setAttribute("aria-hidden", "true");
    modal.innerHTML = `
      <div class="modal-dialog modal-dialog-centered">
        <div class="modal-content border-0 shadow-lg bk-delete-supplier-modal">
          <div class="modal-body text-center px-4 pt-4 pb-2">
            <div class="bk-delete-supplier-icon" aria-hidden="true">
              <i class="bi bi-trash3"></i>
            </div>
            <h2 class="h5 fw-bold mb-2" id="bk-delete-supplier-title">Delete supplier</h2>
            <p class="mb-2">Delete <strong id="bk-delete-supplier-name"></strong>?</p>
            <p class="small text-muted mb-0">Closed invoices keep the supplier name. Suppliers with draft or open invoices cannot be deleted.</p>
          </div>
          <div class="modal-footer border-0 justify-content-center gap-2 pb-4 pt-3">
            <button type="button" class="btn btn-outline-secondary px-4" data-bs-dismiss="modal">Cancel</button>
            <button type="button" class="btn btn-danger fw-semibold px-4" id="bk-delete-supplier-confirm">Delete supplier</button>
          </div>
        </div>
      </div>`;
    document.body.appendChild(modal);
    return modal;
  }

  function init() {
    const page = document.querySelector(".bk-suppliers-page");
    if (!page || page.dataset.bkSupplierDeleteReady === "1") return;
    if (!window.bootstrap || !bootstrap.Modal) return;

    const forms = [...page.querySelectorAll('form[action*="DeleteSupplier"], form[data-bk-supplier-delete]')];
    if (!forms.length) return;

    page.dataset.bkSupplierDeleteReady = "1";
    const modalEl = ensureModal();
    const modal = bootstrap.Modal.getOrCreateInstance(modalEl);
    const nameEl = document.getElementById("bk-delete-supplier-name");
    const confirmBtn = document.getElementById("bk-delete-supplier-confirm");
    let pendingForm = null;

    forms.forEach((form) => {
      form.removeAttribute("onsubmit");
      form.setAttribute("data-bk-supplier-delete", "");
      if (!form.getAttribute("data-supplier-name")) {
        const row = form.closest("tr");
        const name = row?.children[1]?.textContent?.trim() || "this supplier";
        form.setAttribute("data-supplier-name", name);
      }

      form.addEventListener("submit", (e) => {
        if (form.dataset.bkConfirmed === "1") return;
        e.preventDefault();
        pendingForm = form;
        if (nameEl) nameEl.textContent = form.getAttribute("data-supplier-name") || "this supplier";
        modal.show();
      });
    });

    confirmBtn?.addEventListener("click", () => {
      if (!pendingForm) return;
      const form = pendingForm;
      pendingForm = null;
      form.dataset.bkConfirmed = "1";
      modal.hide();
      form.submit();
    });

    modalEl.addEventListener("hidden.bs.modal", () => {
      pendingForm = null;
    });
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", init);
  } else {
    init();
  }
})();
