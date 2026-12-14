// Modal behaviour for the employer job post/edit dialog.
// Mirrors ConfirmDialog.razor.js: native <dialog> + showModal() so the browser
// handles the backdrop, focus trap, Escape and focus return.
window.hotjobJobDialog = {
    open(id, ref) {
        const dialog = document.getElementById(id);
        if (!dialog || dialog.open) return;

        dialog.hotjobRef = ref;
        // Snapshot once, so "dirty" means "differs from what the dialog opened with".
        const form = dialog.querySelector("form");
        dialog.hotjobSnapshot = form ? new FormData(form) : null;

        dialog.showModal();
        dialog.querySelector("[autofocus]")?.focus();
    },

    focusFirst(id) {
        document.getElementById(id)?.querySelector("[autofocus]")?.focus();
    },

    requestClose(id) {
        const dialog = document.getElementById(id);
        if (!dialog?.open) return;

        if (isDirty(dialog)) {
            // Let Blazor ask before throwing away a filled-in form.
            dialog.hotjobRef?.invokeMethodAsync("OnDiscardRequested");
            return;
        }

        dialog.close();
    },

    close(id) {
        const dialog = document.getElementById(id);
        if (dialog?.open) dialog.close();
    }
};

function isDirty(dialog) {
    const form = dialog.querySelector("form");
    if (!form || !dialog.hotjobSnapshot) return false;

    const start = dialog.hotjobSnapshot;
    const now = new FormData(form);
    const keys = new Set([...start.keys(), ...now.keys()]);
    for (const key of keys) {
        if (now.getAll(key).join("\u0000") !== start.getAll(key).join("\u0000")) return true;
    }
    return false;
}

// Backdrop clicks land on the <dialog> element itself.
document.addEventListener("click", (event) => {
    const dialog = event.target;
    if (dialog instanceof HTMLDialogElement && dialog.classList.contains("ej-dialog")) {
        window.hotjobJobDialog.requestClose(dialog.id);
    }
});

// Escape does not bubble; capture it before the browser closes the dialog so a
// filled-in form still gets the discard prompt.
document.addEventListener("cancel", (event) => {
    const dialog = event.target;
    if (!(dialog instanceof HTMLDialogElement) || !dialog.classList.contains("ej-dialog")) return;
    event.preventDefault();
    window.hotjobJobDialog.requestClose(dialog.id);
}, true);
