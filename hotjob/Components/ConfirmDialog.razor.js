window.hotjobConfirmDialog = {
    open(id) {
        const dialog = document.getElementById(id);
        if (dialog && !dialog.open) dialog.showModal();
    },
    close(id) {
        const dialog = document.getElementById(id);
        if (dialog?.open) dialog.close();
    }
};

document.addEventListener("click", (event) => {
    if (event.target instanceof HTMLDialogElement && event.target.classList.contains("confirm-dialog")) {
        event.target.close();
    }
});