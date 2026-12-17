// Plexa · comportamiento de cliente (htmx + Alpine + Chart.js)
(function () {
  "use strict";

  const reduceMotion = window.matchMedia("(prefers-reduced-motion: reduce)").matches;
  const i18n = window.plexaI18n || {};
  const t = (key, fallback) => i18n[key] || fallback;

  const modalRoot = () => document.getElementById("modal-root");

  /* ---------------------------------- Toasts --------------------------------- */
  function toastContainer() {
    let el = document.getElementById("toasts");
    if (!el) {
      el = document.createElement("div");
      el.id = "toasts";
      el.className = "plx-toasts";
      el.setAttribute("aria-live", "polite");
      document.body.appendChild(el);
    }
    // Un <dialog> modal vive en la capa superior: el aviso debe estar dentro para verse y poder cerrarse.
    const dialogs = document.querySelectorAll("dialog[open]");
    const host = dialogs.length ? dialogs[dialogs.length - 1] : document.body;
    if (el.parentElement !== host) host.appendChild(el);
    return el;
  }

  function showToast(type, message) {
    if (!message) return;
    const tones = { success: "border-brand-500", error: "border-danger-500", info: "border-cyan-500" };
    const icons = { success: "✓", error: "!", info: "i" };
    const el = document.createElement("div");
    el.className = `pointer-events-auto flex items-start gap-3 rounded-xl border-l-4 bg-white p-3 text-ink-900 shadow-card ring-1 ring-ink-200 ${tones[type] || tones.info}`;
    if (type === "error") el.setAttribute("role", "alert");
    el.innerHTML = `
      <span aria-hidden="true" class="mt-0.5 grid size-5 shrink-0 place-items-center rounded-full bg-ink-100 text-xs font-semibold">${icons[type] || "i"}</span>
      <p class="flex-1 text-sm">${escapeHtml(message)}</p>
      <button type="button" class="-m-1 grid size-7 shrink-0 place-items-center rounded-lg text-ink-400 hover:bg-ink-100 hover:text-ink-900" aria-label="${escapeHtml(t("dismiss", "Dismiss"))}">×</button>`;
    el.querySelector("button").addEventListener("click", () => el.remove());
    toastContainer().appendChild(el);

    // Un error necesita más tiempo de lectura; el aviso espera mientras se lee.
    const life = type === "error" ? 8000 : 4200;
    let timer = null;
    const arm = () => { timer = window.setTimeout(() => el.remove(), life); };
    const hold = () => window.clearTimeout(timer);
    el.addEventListener("mouseenter", hold);
    el.addEventListener("mouseleave", arm);
    el.addEventListener("focusin", hold);
    el.addEventListener("focusout", arm);
    arm();
  }

  function escapeHtml(value) {
    return String(value).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  }

  window.plexaToast = showToast;

  // htmx emite este evento a partir de la cabecera HX-Trigger.
  document.body.addEventListener("toast", (event) => {
    const detail = event.detail || {};
    showToast(detail.type || "info", detail.message);
  });

  /* ------------------------------ Peticiones htmx ---------------------------- */
  const csrfToken = () => document.querySelector('meta[name="csrf-token"]')?.content || "";
  const hasToast = (xhr) => (xhr.getResponseHeader("HX-Trigger") || "").includes('"toast"');

  document.body.addEventListener("htmx:configRequest", (event) => {
    if (event.detail.verb !== "get") event.detail.headers["X-CSRF-TOKEN"] = csrfToken();
  });

  // 422 = formulario con errores: se pinta el parcial recibido. Sin cuerpo, basta con el aviso.
  document.body.addEventListener("htmx:beforeSwap", (event) => {
    if (event.detail.xhr.status === 422) {
      event.detail.shouldSwap = event.detail.xhr.responseText.trim().length > 0;
      event.detail.isError = false;
    }
  });

  document.body.addEventListener("htmx:responseError", (event) => {
    const xhr = event.detail.xhr;
    if (xhr.status === 401 || hasToast(xhr) || event.target.closest?.("[data-quiet]")) return;
    const messages = {
      403: t("errorForbidden", "You do not have permission to do that."),
      404: t("errorNotFound", "That item no longer exists."),
      413: t("errorTooLarge", "The file is too large.")
    };
    showToast("error", messages[xhr.status] || t("errorGeneric", "Something went wrong. Try again."));
  });

  document.body.addEventListener("htmx:sendError", (event) => {
    restoreDrag();
    if (event.target.closest?.("[data-quiet]")) return;
    showToast("error", t("errorOffline", "No connection. Check your network and try again."));
  });

  let pending = 0;
  function trackRequest(event, delta) {
    if (event.target.closest?.("[data-quiet]")) return;
    pending = Math.max(0, pending + delta);
    document.documentElement.classList.toggle("is-loading", pending > 0);
  }
  document.body.addEventListener("htmx:beforeSend", (event) => trackRequest(event, 1));
  document.addEventListener("htmx:afterRequest", (event) => trackRequest(event, -1));

  /* --------------------------- Botones mientras envían ------------------------ */
  function setBusy(form, busy, submitter) {
    form.querySelectorAll('button[type="submit"]').forEach((button) => {
      button.disabled = busy;
      if (busy && button === (submitter || form.querySelector('button[type="submit"]'))) {
        button.setAttribute("aria-busy", "true");
      } else {
        button.removeAttribute("aria-busy");
      }
    });
  }

  document.body.addEventListener("htmx:beforeRequest", (event) => {
    if (event.detail.elt.tagName === "FORM" && event.detail.requestConfig.verb !== "get") setBusy(event.detail.elt, true);
  });
  document.body.addEventListener("htmx:afterRequest", (event) => {
    if (event.detail.elt.tagName === "FORM") setBusy(event.detail.elt, false);
  });

  document.addEventListener("submit", (event) => {
    const form = event.target;
    if (event.defaultPrevented || form.method !== "post" || form.hasAttribute("hx-post")) return;
    // Tras el envío: así el botón pulsado todavía aporta su name/value.
    window.setTimeout(() => setBusy(form, true, event.submitter), 0);
  });
  window.addEventListener("pageshow", (event) => {
    if (event.persisted) document.querySelectorAll("form").forEach((form) => setBusy(form, false));
  });

  /* ------------------------------- Confirmación ------------------------------ */
  function askConfirm(question, actionLabel) {
    return new Promise((resolve) => {
      const dialog = document.createElement("dialog");
      dialog.className = "plx-modal max-w-sm";
      dialog.setAttribute("role", "alertdialog");
      dialog.setAttribute("aria-labelledby", "plx-confirm-text");
      dialog.innerHTML = `
        <form method="dialog" class="p-6">
          <p id="plx-confirm-text" class="text-base font-medium">${escapeHtml(question)}</p>
          <div class="mt-6 flex justify-end gap-2">
            <button value="cancel" class="plx-btn-secondary" autofocus>${escapeHtml(t("cancel", "Cancel"))}</button>
            <button value="ok" class="plx-btn-danger">${escapeHtml(actionLabel || t("confirm", "Confirm"))}</button>
          </div>
        </form>`;
      dialog.addEventListener("close", () => {
        const toasts = dialog.querySelector("#toasts");
        if (toasts) document.body.appendChild(toasts);
        dialog.remove();
        resolve(dialog.returnValue === "ok");
      });
      document.body.appendChild(dialog);
      dialog.showModal();
    });
  }

  const confirmLabel = (el) => el.dataset.confirmLabel || (el.tagName === "BUTTON" ? el.textContent.trim() : "");

  document.body.addEventListener("htmx:confirm", (event) => {
    if (!event.detail.question) return;
    event.preventDefault();
    askConfirm(event.detail.question, confirmLabel(event.detail.elt)).then((ok) => {
      if (ok) event.detail.issueRequest(true);
    });
  });

  document.addEventListener("submit", (event) => {
    const form = event.target;
    if (!form.dataset.confirm || form.dataset.confirmed) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    askConfirm(form.dataset.confirm, form.dataset.confirmLabel).then((ok) => {
      if (!ok) return;
      form.dataset.confirmed = "1";
      form.requestSubmit();
    });
  }, true);

  /* ---------------------------------- Modales -------------------------------- */
  let opener = null;

  function closeModal() {
    const root = modalRoot();
    const dialog = root?.querySelector("dialog");
    if (!dialog) return;
    const toasts = dialog.querySelector("#toasts");
    if (toasts) document.body.appendChild(toasts);
    if (dialog.open) dialog.close();
    root.innerHTML = "";
    document.body.style.overflow = "";

    const url = new URL(window.location.href);
    if (url.searchParams.has("task")) {
      url.searchParams.delete("task");
      history.replaceState(history.state, "", url);
    }

    // El tablero puede haberse repintado: si el origen ya no existe, se busca su tarjeta.
    const target = opener?.el.isConnected ? opener.el : document.getElementById(opener?.id)?.querySelector("button, a");
    target?.focus();
    opener = null;
  }

  async function requestClose(dialog) {
    if (dialog.dataset.dirty && !(await askConfirm(t("discard", "Discard your changes?"), t("discardAction", "Discard")))) return;
    if (modalRoot()?.contains(dialog)) closeModal();
    else dialog.close();
  }

  window.plexaCloseModal = closeModal;
  document.body.addEventListener("closeModal", closeModal);

  document.body.addEventListener("htmx:beforeRequest", (event) => {
    const el = event.detail.elt;
    if (event.detail.target?.id === "modal-root" && !modalRoot().contains(el) && el !== document.body) {
      opener = { el, id: el.closest("[id]")?.id };
    }
  });

  document.body.addEventListener("htmx:beforeSwap", (event) => {
    const toasts = event.detail.target?.querySelector?.("#toasts");
    if (toasts) document.body.appendChild(toasts);
  });

  document.body.addEventListener("htmx:afterSwap", (event) => {
    const target = event.detail.target;
    if (!target || target.id !== "modal-root") return;
    const dialog = target.querySelector("dialog");
    if (!dialog) {
      document.body.style.overflow = "";
      return;
    }
    if (!dialog.open) dialog.showModal();
    document.body.style.overflow = "hidden";
    (dialog.querySelector('[aria-invalid="true"]') || dialog.querySelector("[autofocus]") || dialog.querySelector("button"))?.focus();
    if (dialog.querySelector('[aria-invalid="true"], [role="alert"][data-form-error]')) dialog.dataset.dirty = "1";

    // Enlace compartible a la tarea, conservando los filtros activos.
    if (dialog.dataset.taskId && window.location.pathname === "/board") {
      const url = new URL(window.location.href);
      url.searchParams.set("task", dialog.dataset.taskId);
      history.replaceState(history.state, "", url);
    }
  });

  document.addEventListener("input", (event) => {
    const dialog = event.target.closest("dialog[data-guard]");
    if (dialog) dialog.dataset.dirty = "1";
  });

  // Esc: los eventos cancel/close no burbujean, se capturan.
  document.addEventListener("cancel", (event) => {
    if (event.target.tagName !== "DIALOG" || !event.target.dataset.dirty) return;
    event.preventDefault();
    requestClose(event.target);
  }, true);
  document.addEventListener("close", (event) => {
    if (modalRoot()?.contains(event.target)) closeModal();
  }, true);

  // Clic fuera: solo si empezó fuera (seleccionar texto y soltar en el fondo no debe cerrar).
  let pressedOn = null;
  document.addEventListener("pointerdown", (event) => { pressedOn = event.target; });
  document.addEventListener("click", (event) => {
    const dialog = event.target;
    if (dialog.tagName === "DIALOG" && pressedOn === dialog && dialog.getAttribute("role") !== "alertdialog") requestClose(dialog);
  });

  /* ------------------------------ Navegación activa -------------------------- */
  document.body.addEventListener("htmx:pushedIntoHistory", (event) => {
    document.querySelectorAll("[data-nav-sync]").forEach((nav) => {
      const links = [...nav.querySelectorAll("a[href]")];
      const current = links.find((a) => a.getAttribute("href") === event.detail.path);
      if (!current) return;
      links.forEach((a) => a.removeAttribute("aria-current"));
      current.setAttribute("aria-current", "page");
      current.querySelector("[data-unread]")?.remove();
    });
  });

  /* ------------------------------- Atajos teclado ---------------------------- */
  const isTyping = (el) =>
    el && (el.tagName === "INPUT" || el.tagName === "TEXTAREA" || el.tagName === "SELECT" || el.isContentEditable);

  const focusSearch = () => document.getElementById("global-search")?.focus();

  document.addEventListener("keydown", (event) => {
    if (document.querySelector("dialog[open]")) return;

    if ((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === "k") {
      event.preventDefault();
      focusSearch();
      return;
    }

    if (isTyping(document.activeElement) || event.metaKey || event.ctrlKey || event.altKey) return;

    if (event.key === "/") {
      event.preventDefault();
      focusSearch();
    } else if (event.key.toLowerCase() === "n" && !event.shiftKey && modalRoot()) {
      event.preventDefault();
      const trigger = document.querySelector("[data-shortcut-new-task]");
      if (trigger) trigger.click();
      else htmx.ajax("GET", "/tasks/new", { target: "#modal-root", swap: "innerHTML" });
    } else if (event.key === "?") {
      event.preventDefault();
      showToast("info", t("shortcuts", "Shortcuts: / search · N new task · Esc close · ? help"));
    }
  });

  // Flechas para recorrer las sugerencias del buscador.
  document.addEventListener("keydown", (event) => {
    if (event.key !== "ArrowDown" && event.key !== "ArrowUp") return;
    const search = event.target.closest?.("[data-search]");
    if (!search) return;
    const items = [...search.querySelectorAll("[data-suggestions] a")];
    if (!items.length) return;
    event.preventDefault();
    const next = items.indexOf(document.activeElement) + (event.key === "ArrowDown" ? 1 : -1);
    if (next < 0) search.querySelector("input")?.focus();
    else items[Math.min(next, items.length - 1)].focus();
  });

  /* ------------------------------ Arrastrar tareas --------------------------- */
  let drag = null;

  function restoreDrag() {
    if (drag?.dropped) drag.parent.insertBefore(drag.card, drag.next?.isConnected ? drag.next : null);
    drag = null;
  }

  document.addEventListener("dragstart", (event) => {
    const card = event.target.closest?.("[data-task-card]");
    if (!card) return;
    drag = { card, parent: card.parentElement, next: card.nextElementSibling, from: card.closest("[data-drop-status]")?.dataset.dropStatus };
    event.dataTransfer.effectAllowed = "move";
    event.dataTransfer.setData("text/plain", card.dataset.taskCard);
    card.classList.add("opacity-50");
  });
  document.addEventListener("dragover", (event) => {
    const column = drag && event.target.closest?.("[data-drop-status]");
    document.querySelectorAll(".is-drop-target").forEach((el) => el !== column && el.classList.remove("is-drop-target"));
    if (!column) return;
    event.preventDefault();
    if (column.dataset.dropStatus !== drag.from) column.classList.add("is-drop-target");
  });
  document.addEventListener("dragend", () => {
    document.querySelectorAll(".is-drop-target").forEach((el) => el.classList.remove("is-drop-target"));
    if (!drag) return;
    drag.card.classList.remove("opacity-50");
    if (!drag.dropped) drag = null;
  });
  document.addEventListener("drop", (event) => {
    const column = drag && event.target.closest?.("[data-drop-status]");
    if (!column) return;
    event.preventDefault();
    const status = column.dataset.dropStatus;
    if (status === drag.from) return;
    drag.dropped = true;
    column.querySelector("[data-cards]").prepend(drag.card);
    // El servidor decide: tanto si acepta como si rechaza, emite task:changed y el tablero se repinta.
    htmx.ajax("POST", "/board/move", { values: { id: drag.card.dataset.taskCard, status }, target: "body", swap: "none" });
  });

  /* ---------------------------------- Gráficos ------------------------------- */
  const palette = {
    ink: "#0F2A3D",
    ink400: "#5C6F7E",
    grid: "#EEF3F6",
    brand: "#0AA58A",
    cyan: "#00AEC0",
    accent: "#F28C28",
    danger: "#D9503F",
    todo: "#C9CED6",
    progress: "#7FD6E0",
    review: "#F6B98A",
    done: "#8FD9C5"
  };

  window.plexaCharts = { palette };

  if (typeof Chart !== "undefined") {
    Chart.defaults.font.family = "Jost, ui-sans-serif, system-ui, sans-serif";
    Chart.defaults.color = palette.ink400;
    Chart.defaults.borderColor = palette.grid;
    if (reduceMotion) Chart.defaults.animation = false;
  }

  /* ---------------------------------- Timer ---------------------------------- */
  window.plexaTimer = function (initial) {
    return {
      taskId: initial.taskId,
      running: initial.running,
      seconds: initial.seconds || 0,
      busy: false,
      timer: null,
      init() {
        if (this.running) this.startTicking();
      },
      startTicking() {
        this.stopTicking();
        this.timer = window.setInterval(() => { this.seconds += 1; }, 1000);
      },
      stopTicking() {
        if (this.timer) window.clearInterval(this.timer);
        this.timer = null;
      },
      async toggle() {
        if (this.busy) return;
        this.busy = true;
        try {
          const endpoint = this.running
            ? `/api/v1/time/timer/stop`
            : `/api/v1/time/timer/start?taskId=${this.taskId}`;
          const response = await fetch(endpoint, {
            method: "POST",
            headers: { "X-CSRF-TOKEN": csrfToken(), "X-Requested-With": "fetch" }
          });
          if (!response.ok) throw new Error("timer");
          this.running = !this.running;
          if (this.running) {
            this.startTicking();
            showToast("success", t("timerStarted", "Timer started"));
          } else {
            this.stopTicking();
            showToast("success", t("timerStopped", "Timer stopped"));
          }
          document.body.dispatchEvent(new CustomEvent("task:changed"));
        } catch (_) {
          showToast("error", t("timerError", "The timer could not be updated."));
        } finally {
          this.busy = false;
        }
      },
      label() {
        const h = Math.floor(this.seconds / 3600);
        const m = Math.floor((this.seconds % 3600) / 60);
        const s = this.seconds % 60;
        return h > 0
          ? `${h}:${String(m).padStart(2, "0")}:${String(s).padStart(2, "0")}`
          : `${m}:${String(s).padStart(2, "0")}`;
      }
    };
  };

  /* --------------------------- Refresco de tablero --------------------------- */
  document.body.addEventListener("task:changed", () => {
    drag = null;
    if (!window.htmx) return;
    const url = window.location.pathname + window.location.search;
    for (const selector of ["#board-results", "#project-tab"]) {
      if (document.querySelector(selector)) {
        htmx.ajax("GET", url, { target: selector, swap: "outerHTML" });
        return;
      }
    }
    if (document.querySelector("[data-live]")) {
      htmx.ajax("GET", url, { target: "[data-live]", select: "[data-live]", swap: "outerHTML" });
    }
  });

  document.body.addEventListener("project:changed", () => {
    if (window.htmx && document.getElementById("project-tab")) {
      htmx.ajax("GET", window.location.pathname + window.location.search, { target: "#project-tab", swap: "outerHTML" });
    }
  });

  document.body.addEventListener("notifications:changed", () => {
    const badge = document.getElementById("notification-badge");
    if (badge) {
      badge.textContent = "";
      badge.hidden = true;
    }
  });

  document.body.addEventListener("calendar:changed", () => {
    const body = document.getElementById("calendar-body");
    if (body && window.htmx) {
      htmx.ajax("GET", window.location.pathname + window.location.search, { target: "#calendar-body", swap: "outerHTML" });
    }
  });

  /* ------------------------- Mensajes: autoscroll ---------------------------- */
  const messagesList = () => document.getElementById("messages-list");
  let wasAtEnd = true;

  function scrollMessagesToEnd() {
    const list = messagesList();
    if (list) list.scrollTop = list.scrollHeight;
  }

  // Al sondear mensajes nuevos solo se baja si ya se estaba leyendo el final.
  document.body.addEventListener("htmx:beforeSwap", () => {
    const list = messagesList();
    wasAtEnd = !list || list.scrollHeight - list.scrollTop - list.clientHeight < 60;
  });
  document.body.addEventListener("htmx:afterSwap", (event) => {
    const id = event.detail.target?.id;
    if (id === "thread-panel" || (id === "messages-list" && wasAtEnd)) scrollMessagesToEnd();
  });

  document.addEventListener("DOMContentLoaded", scrollMessagesToEnd);

  // Enter envía, Shift+Enter hace salto de línea.
  document.addEventListener("keydown", (event) => {
    if (event.target.id !== "message-body" || event.key !== "Enter" || event.shiftKey || event.isComposing) return;
    event.preventDefault();
    if (event.target.value.trim()) event.target.form.requestSubmit();
  });

  /* ------------------------------ Sondeo suave ------------------------------- */
  let polling = null;

  function poll() {
    if (document.hidden) return;
    fetch("/notifications/unread", { headers: { "X-Requested-With": "fetch" } })
      .then((r) => {
        if (r.status === 401) window.clearInterval(polling);
        return r.ok ? r.json() : null;
      })
      .then((data) => {
        if (!data) return;
        const badge = document.getElementById("notification-badge");
        if (badge) {
          badge.textContent = data.notifications > 9 ? "9+" : String(data.notifications);
          badge.hidden = data.notifications === 0;
        }
        const chat = document.getElementById("messages-badge");
        if (chat) {
          chat.textContent = data.messages > 9 ? "9+" : String(data.messages);
          chat.hidden = data.messages === 0;
        }
      })
      .catch(() => {});
  }

  if (document.getElementById("notification-badge")) {
    polling = window.setInterval(poll, 60000);
  }
})();
