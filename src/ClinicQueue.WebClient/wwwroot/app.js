/**
 * Cấu hình địa chỉ các dịch vụ backend (chỉnh sửa tại đây nếu đổi port/host)
 */
const CONFIG = {
  API_BASE_URL: "http://localhost:5001",
  SIGNALR_HUB_URL: "http://localhost:5002/hubs/queue",
};

const STATUS_MAP = {
  0: { key: "Pending", label: "Chờ cấp số", badgeClass: "badge-pending" },
  1: { key: "Queued", label: "Đang chờ khám", badgeClass: "badge-queued" },
  2: { key: "Serving", label: "Đang phục vụ", badgeClass: "badge-serving" },
  3: { key: "Completed", label: "Hoàn tất", badgeClass: "badge-completed" },
  4: { key: "Cancelled", label: "Đã hủy", badgeClass: "badge-cancelled" },
  pending: { key: "Pending", label: "Chờ cấp số", badgeClass: "badge-pending" },
  queued: { key: "Queued", label: "Đang chờ khám", badgeClass: "badge-queued" },
  serving: { key: "Serving", label: "Đang phục vụ", badgeClass: "badge-serving" },
  completed: { key: "Completed", label: "Hoàn tất", badgeClass: "badge-completed" },
  cancelled: { key: "Cancelled", label: "Đã hủy", badgeClass: "badge-cancelled" },
};

const state = {
  doctors: [],
  selectedDoctorId: null,
  selectedSlotId: null,
  slots: [],
  queueDoctorId: null,
  joinedDoctorGroup: null,
  joinedAppointmentGroups: new Set(),
  latestAppointment: null,
  lookupAppointment: null,
  hubConnection: null,
  eventLogs: [],
  pendingCancelCallback: null,
};

const el = (id) => document.getElementById(id);

function escapeHtml(value) {
  return String(value ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");
}

function normalizeStatus(status) {
  if (typeof status === "number" && STATUS_MAP[status]) {
    return STATUS_MAP[status];
  }
  const key = String(status ?? "pending").trim().toLowerCase();
  return STATUS_MAP[key] || { key: String(status ?? "Pending"), label: String(status ?? "Chờ cấp số"), badgeClass: "badge-pending" };
}

function getField(obj, ...names) {
  if (!obj || typeof obj !== "object") return undefined;
  for (const name of names) {
    if (obj[name] !== undefined && obj[name] !== null) return obj[name];
    const pascal = name[0].toUpperCase() + name.slice(1);
    if (obj[pascal] !== undefined && obj[pascal] !== null) return obj[pascal];
  }
  return undefined;
}

function formatTime(timeVal) {
  if (!timeVal) return "—";
  const str = String(timeVal);
  // Handle "08:00:00" or ISO datetime
  if (str.includes("T")) {
    const dt = new Date(str);
    if (!Number.isNaN(dt.getTime())) {
      return dt.toLocaleTimeString("vi-VN", { hour: "2-digit", minute: "2-digit" });
    }
  }
  const parts = str.split(":");
  if (parts.length >= 2) return `${parts[0].padStart(2, "0")}:${parts[1].padStart(2, "0")}`;
  return str;
}

function formatDate(dateVal) {
  if (!dateVal) return "";
  const dt = new Date(dateVal);
  if (Number.isNaN(dt.getTime())) return String(dateVal);
  return dt.toLocaleDateString("vi-VN");
}

function formatDateTime(dateVal) {
  if (!dateVal) return "—";
  const dt = new Date(dateVal);
  if (Number.isNaN(dt.getTime())) return String(dateVal);
  return dt.toLocaleString("vi-VN", {
    hour: "2-digit",
    minute: "2-digit",
    second: "2-digit",
    day: "2-digit",
    month: "2-digit",
    year: "numeric",
  });
}

function getDoctorById(doctorId) {
  return state.doctors.find((d) => Number(getField(d, "id")) === Number(doctorId));
}

function showGlobalAlert(message) {
  const box = el("global-alert");
  if (!message) {
    box.hidden = true;
    box.textContent = "";
    return;
  }
  box.textContent = message;
  box.hidden = false;
}

function showToast(message, type = "success") {
  const container = el("toast-container");
  const toast = document.createElement("div");
  toast.className = `toast toast-${type}`;
  toast.textContent = message;
  container.appendChild(toast);
  setTimeout(() => {
    toast.style.opacity = "0";
    toast.style.transition = "opacity 0.25s";
    setTimeout(() => toast.remove(), 260);
  }, 4200);
}

function addEventLog(message) {
  const time = new Date().toLocaleTimeString("vi-VN", { hour: "2-digit", minute: "2-digit", second: "2-digit" });
  state.eventLogs.unshift(`[${time}] ${message}`);
  if (state.eventLogs.length > 20) state.eventLogs.pop();

  const ul = el("event-log-list");
  if (state.eventLogs.length === 0) {
    ul.innerHTML = `<li class="event-log-empty">Chưa có sự kiện nào.</li>`;
    return;
  }
  ul.innerHTML = state.eventLogs.map((item) => `<li>${escapeHtml(item)}</li>`).join("");
}

function setConnectionBadge(status, text) {
  const badge = el("signalr-status");
  badge.className = `conn-badge conn-${status}`;
  el("signalr-status-text").textContent = text;
  el("btn-reconnect").hidden = status === "connected";
}

function flashElement(id) {
  const node = el(id);
  if (!node) return;
  node.classList.remove("flash");
  void node.offsetWidth;
  node.classList.add("flash");
}

async function apiFetch(path, options = {}) {
  const url = `${CONFIG.API_BASE_URL}${path}`;
  const response = await fetch(url, {
    headers: { "Content-Type": "application/json", ...(options.headers || {}) },
    ...options,
  });

  if (response.status === 204) return null;

  const text = await response.text();
  let data = null;
  if (text) {
    try {
      data = JSON.parse(text);
    } catch {
      data = { message: text };
    }
  }

  if (!response.ok) {
    const errMsg = getField(data, "message", "error", "detail", "title") || `Lỗi HTTP ${response.status}`;
    const err = new Error(errMsg);
    err.status = response.status;
    err.data = data;
    throw err;
  }

  return data;
}

/* ==================== DOCTORS & SLOTS ==================== */

async function loadDoctors() {
  const listEl = el("doctor-list");
  const selectEl = el("queue-doctor-select");
  listEl.innerHTML = `<div class="placeholder">Đang tải danh sách bác sĩ...</div>`;

  try {
    const doctors = await apiFetch("/doctors");
    state.doctors = Array.isArray(doctors) ? doctors : [];
    showGlobalAlert("");

    if (state.doctors.length === 0) {
      listEl.innerHTML = `<div class="placeholder">Chưa có bác sĩ nào trong hệ thống.</div>`;
      selectEl.innerHTML = `<option value="">— Không có bác sĩ —</option>`;
      return;
    }

    renderDoctors();
    renderQueueDoctorSelect();

    if (!state.selectedDoctorId) {
      await selectBookingDoctor(getField(state.doctors[0], "id"));
    } else {
      await loadSlots(state.selectedDoctorId);
    }

    if (!state.queueDoctorId) {
      await selectQueueDoctor(getField(state.doctors[0], "id"));
    } else {
      await loadQueue(state.queueDoctorId);
    }
  } catch (err) {
    listEl.innerHTML = `<div class="placeholder">Không kết nối được API (${escapeHtml(err.message)}).</div>`;
    selectEl.innerHTML = `<option value="">— Lỗi kết nối API —</option>`;
    showGlobalAlert(`Không thể kết nối AppointmentApi tại ${CONFIG.API_BASE_URL}. Hãy đảm bảo dịch vụ đang chạy và bật CORS cho ${window.location.origin}.`);
  }
}

function renderDoctors() {
  const listEl = el("doctor-list");
  listEl.innerHTML = state.doctors
    .map((doc) => {
      const id = getField(doc, "id");
      const name = getField(doc, "name") || `Bác sĩ #${id}`;
      const specialty = getField(doc, "specialty") || "Đa khoa";
      const room = getField(doc, "roomNumber") || "—";
      const selected = Number(id) === Number(state.selectedDoctorId) ? "selected" : "";
      return `
        <button type="button" class="doctor-card ${selected}" data-doctor-id="${escapeHtml(id)}">
          <div class="doctor-name">${escapeHtml(name)}</div>
          <div class="doctor-specialty">${escapeHtml(specialty)}</div>
          <div class="doctor-room">Phòng ${escapeHtml(room)}</div>
        </button>
      `;
    })
    .join("");

  listEl.querySelectorAll(".doctor-card").forEach((btn) => {
    btn.addEventListener("click", () => selectBookingDoctor(Number(btn.dataset.doctorId)));
  });
}

function renderQueueDoctorSelect() {
  const selectEl = el("queue-doctor-select");
  selectEl.innerHTML = state.doctors
    .map((doc) => {
      const id = getField(doc, "id");
      const name = getField(doc, "name") || `Bác sĩ #${id}`;
      const specialty = getField(doc, "specialty") || "";
      const room = getField(doc, "roomNumber") || "";
      const selected = Number(id) === Number(state.queueDoctorId) ? "selected" : "";
      return `<option value="${escapeHtml(id)}" ${selected}>${escapeHtml(name)} — ${escapeHtml(specialty)}${room ? ` (Phòng ${escapeHtml(room)})` : ""}</option>`;
    })
    .join("");
}

async function selectBookingDoctor(doctorId) {
  state.selectedDoctorId = Number(doctorId);
  state.selectedSlotId = null;
  renderDoctors();
  await loadSlots(state.selectedDoctorId);
}

async function loadSlots(doctorId) {
  const slotListEl = el("slot-list");
  const hintEl = el("slot-hint");
  slotListEl.innerHTML = `<div class="placeholder">Đang tải khung giờ...</div>`;
  hintEl.textContent = "";

  try {
    const slots = await apiFetch(`/doctors/${doctorId}/slots`);
    state.slots = Array.isArray(slots) ? slots : [];

    if (state.slots.length === 0) {
      slotListEl.innerHTML = `<div class="placeholder">Không có khung giờ khám khả dụng.</div>`;
      return;
    }

    const firstDate = getField(state.slots[0], "date");
    if (firstDate) hintEl.textContent = `Ngày ${formatDate(firstDate)}`;

    renderSlots();
  } catch (err) {
    slotListEl.innerHTML = `<div class="placeholder">Lỗi tải khung giờ: ${escapeHtml(err.message)}</div>`;
  }
}

function renderSlots() {
  const slotListEl = el("slot-list");
  slotListEl.innerHTML = state.slots
    .map((slot) => {
      const id = getField(slot, "id");
      const start = formatTime(getField(slot, "startTime"));
      const end = formatTime(getField(slot, "endTime"));
      const maxCap = Number(getField(slot, "maxCapacity") ?? 0);
      const booked = Number(getField(slot, "bookedCount") ?? 0);
      const remaining = Math.max(0, maxCap - booked);
      const isAvailField = getField(slot, "isAvailable");
      const available = isAvailField === undefined ? remaining > 0 : Boolean(isAvailField) && remaining > 0;
      const selected = Number(id) === Number(state.selectedSlotId) ? "selected" : "";
      return `
        <button type="button" class="slot-chip ${selected}" data-slot-id="${escapeHtml(id)}" ${available ? "" : "disabled"}>
          <div class="slot-time">${escapeHtml(start)} - ${escapeHtml(end)}</div>
          <div class="slot-cap">${available ? `Còn ${remaining}/${maxCap} chỗ` : "Đã đầy"}</div>
        </button>
      `;
    })
    .join("");

  slotListEl.querySelectorAll(".slot-chip:not(:disabled)").forEach((btn) => {
    btn.addEventListener("click", () => {
      state.selectedSlotId = Number(btn.dataset.slotId);
      renderSlots();
    });
  });
}

/* ==================== BOOKING ==================== */

async function handleBookingSubmit(event) {
  event.preventDefault();
  const errorEl = el("booking-error");
  errorEl.hidden = true;

  const patientName = el("patient-name").value.trim();
  const patientPhone = el("patient-phone").value.trim();
  const notes = el("patient-notes").value.trim();

  if (!state.selectedDoctorId) {
    errorEl.textContent = "Vui lòng chọn bác sĩ khám.";
    errorEl.hidden = false;
    return;
  }
  if (!state.selectedSlotId) {
    errorEl.textContent = "Vui lòng chọn một khung giờ còn trống.";
    errorEl.hidden = false;
    return;
  }
  if (!patientName) {
    errorEl.textContent = "Vui lòng nhập họ tên bệnh nhân.";
    errorEl.hidden = false;
    el("patient-name").focus();
    return;
  }
  if (!patientPhone) {
    errorEl.textContent = "Vui lòng nhập số điện thoại liên hệ.";
    errorEl.hidden = false;
    el("patient-phone").focus();
    return;
  }

  const submitBtn = el("btn-submit-booking");
  submitBtn.disabled = true;
  submitBtn.textContent = "Đang gửi yêu cầu...";

  try {
    const payload = {
      patientName,
      patientPhone,
      doctorId: Number(state.selectedDoctorId),
      timeSlotId: Number(state.selectedSlotId),
      notes: notes || null,
    };

    const appointment = await apiFetch("/appointments", {
      method: "POST",
      body: JSON.stringify(payload),
    });

    state.latestAppointment = appointment;
    renderLatestAppointment();

    const apptId = getField(appointment, "id");
    if (apptId) {
      await joinAppointmentGroup(String(apptId));
    }

    showToast("Đã đặt lịch thành công! Đang chờ hệ thống cấp số thứ tự...", "info");
    el("booking-form").reset();
    state.selectedSlotId = null;

    await loadSlots(state.selectedDoctorId);

    // Sync queue board to booked doctor for instant demo visibility
    if (Number(state.queueDoctorId) !== Number(state.selectedDoctorId)) {
      await selectQueueDoctor(state.selectedDoctorId);
    } else {
      await loadQueue(state.queueDoctorId);
    }
  } catch (err) {
    errorEl.textContent = `Không thể đặt lịch: ${err.message}`;
    errorEl.hidden = false;
  } finally {
    submitBtn.disabled = false;
    submitBtn.textContent = "Xác nhận đặt lịch khám";
  }
}

function renderLatestAppointment() {
  const card = el("latest-appointment-card");
  const appt = state.latestAppointment;
  if (!appt) {
    card.hidden = true;
    return;
  }

  card.hidden = false;
  const id = getField(appt, "id") || "—";
  const queueNumber = getField(appt, "queueNumber");
  const statusInfo = normalizeStatus(getField(appt, "status"));
  const doctorId = getField(appt, "doctorId");
  const doctor = getDoctorById(doctorId);
  const doctorName = getField(appt, "doctorName") || getField(doctor, "name") || `Bác sĩ #${doctorId ?? "—"}`;
  const room = getField(appt, "roomNumber") || getField(doctor, "roomNumber") || "—";
  const patientName = getField(appt, "patientName") || "—";
  const patientPhone = getField(appt, "patientPhone") || "—";
  const notes = getField(appt, "notes") || "Không có";
  const createdAt = formatDateTime(getField(appt, "createdAt"));

  const badge = el("ticket-status-badge");
  badge.className = `badge ${statusInfo.badgeClass}`;
  badge.textContent = statusInfo.label;

  el("ticket-queue-number").textContent = queueNumber ? `#${queueNumber}` : "Đang cấp...";
  el("ticket-appointment-id").textContent = String(id);

  el("ticket-details").innerHTML = `
    <div class="detail-item"><span>Bệnh nhân</span><strong>${escapeHtml(patientName)}</strong></div>
    <div class="detail-item"><span>Số điện thoại</span><strong>${escapeHtml(patientPhone)}</strong></div>
    <div class="detail-item"><span>Bác sĩ / Phòng</span><strong>${escapeHtml(doctorName)} (P.${escapeHtml(room)})</strong></div>
    <div class="detail-item"><span>Thời gian đặt</span><strong>${escapeHtml(createdAt)}</strong></div>
    <div class="detail-item" style="grid-column: 1 / -1;"><span>Ghi chú</span><strong>${escapeHtml(notes)}</strong></div>
  `;

  const canCancel = statusInfo.key !== "Cancelled" && statusInfo.key !== "Completed";
  el("btn-cancel-latest").disabled = !canCancel;
}

/* ==================== QUEUE BOARD ==================== */

async function selectQueueDoctor(doctorId) {
  const newId = Number(doctorId);
  if (!newId) return;
  state.queueDoctorId = newId;
  el("queue-doctor-select").value = String(newId);

  const doc = getDoctorById(newId);
  el("kpi-room-info").textContent = doc ? `Phòng ${getField(doc, "roomNumber") || "—"}` : "Phòng —";

  await joinDoctorGroup(newId);
  await loadQueue(newId);
}

async function loadQueue(doctorId) {
  if (!doctorId) return;
  try {
    const data = await apiFetch(`/queues/${doctorId}`);
    renderQueue(data, doctorId);
  } catch (err) {
    el("queue-table-body").innerHTML = `<tr><td colspan="4" class="empty-cell">Không tải được hàng đợi: ${escapeHtml(err.message)}</td></tr>`;
  }
}

function renderQueue(data, doctorId) {
  const currentServing = Number(getField(data, "currentServingNumber") ?? 0);
  const lastIssued = Number(getField(data, "lastIssuedNumber") ?? 0);
  const totalWaiting = Number(getField(data, "totalWaiting") ?? 0);
  const entries =
    getField(data, "entries") ||
    getField(data, "items") ||
    getField(data, "appointments") ||
    getField(data, "queue") ||
    [];

  const doc = getDoctorById(doctorId);
  el("kpi-room-info").textContent = doc ? `Phòng ${getField(doc, "roomNumber") || "—"}` : `Bác sĩ #${doctorId}`;

  el("kpi-serving-number").textContent = currentServing > 0 ? `#${currentServing}` : "—";
  el("kpi-waiting-count").textContent = String(totalWaiting);
  el("kpi-last-issued").textContent = String(lastIssued);
  el("queue-updated-at").textContent = `Cập nhật lúc ${new Date().toLocaleTimeString("vi-VN")}`;

  const servingEntry = Array.isArray(entries)
    ? entries.find((e) => normalizeStatus(getField(e, "status")).key === "Serving")
    : null;
  el("kpi-serving-patient").textContent = servingEntry
    ? getField(servingEntry, "patientName") || "Đang phục vụ"
    : currentServing > 0
      ? "Đang phục vụ"
      : "Chưa có bệnh nhân";

  const tbody = el("queue-table-body");
  if (!Array.isArray(entries) || entries.length === 0) {
    tbody.innerHTML = `<tr><td colspan="4" class="empty-cell">Hàng đợi hiện đang trống.</td></tr>`;
    return;
  }

  tbody.innerHTML = entries
    .map((entry) => {
      const qNum = getField(entry, "queueNumber");
      const patient = getField(entry, "patientName") || "—";
      const notes = getField(entry, "notes") || "";
      const statusInfo = normalizeStatus(getField(entry, "status"));
      const rowClass = statusInfo.key === "Serving" ? "row-serving" : "";
      return `
        <tr class="${rowClass}">
          <td><span class="queue-num-pill">${qNum ? `#${escapeHtml(qNum)}` : "—"}</span></td>
          <td><strong>${escapeHtml(patient)}</strong></td>
          <td><span class="badge ${statusInfo.badgeClass}">${escapeHtml(statusInfo.label)}</span></td>
          <td>${escapeHtml(notes || "—")}</td>
        </tr>
      `;
    })
    .join("");
}

async function handleCallNext() {
  if (!state.queueDoctorId) return;
  const btn = el("btn-call-next");
  btn.disabled = true;
  btn.textContent = "Đang gọi số...";

  try {
    const result = await apiFetch(`/queues/${state.queueDoctorId}/next`, { method: "POST" });
    const nextNum = getField(result, "currentServingNumber", "queueNumber");
    if (nextNum && Number(nextNum) > 0) {
      showToast(`Đang gọi số #${nextNum}`, "success");
    } else {
      showToast("Không còn bệnh nhân nào đang chờ trong hàng đợi.", "warning");
    }
    flashElement("kpi-serving-box");
    await loadQueue(state.queueDoctorId);
  } catch (err) {
    showToast(`Không thể gọi số tiếp theo: ${err.message}`, "danger");
  } finally {
    btn.disabled = false;
    btn.textContent = "Gọi số tiếp theo";
  }
}

/* ==================== LOOKUP & CANCEL ==================== */

async function handleLookupSubmit(event) {
  event.preventDefault();
  const idInput = el("lookup-id-input").value.trim();
  const errEl = el("lookup-error");
  errEl.hidden = true;

  if (!idInput) {
    errEl.textContent = "Vui lòng nhập mã lịch hẹn (Appointment ID).";
    errEl.hidden = false;
    return;
  }

  await lookupAppointmentById(idInput);
}

async function lookupAppointmentById(id) {
  const errEl = el("lookup-error");
  const resultEl = el("lookup-result");
  errEl.hidden = true;

  try {
    const appt = await apiFetch(`/appointments/${encodeURIComponent(id)}`);
    state.lookupAppointment = appt;
    renderLookupAppointment();
    await joinAppointmentGroup(String(id));
  } catch (err) {
    state.lookupAppointment = null;
    resultEl.hidden = true;
    errEl.textContent = `Không tìm thấy lịch hẹn: ${err.message}`;
    errEl.hidden = false;
  }
}

function renderLookupAppointment() {
  const resultEl = el("lookup-result");
  const appt = state.lookupAppointment;
  if (!appt) {
    resultEl.hidden = true;
    return;
  }

  resultEl.hidden = false;
  const id = getField(appt, "id") || "—";
  const queueNumber = getField(appt, "queueNumber");
  const statusInfo = normalizeStatus(getField(appt, "status"));
  const doctorId = getField(appt, "doctorId");
  const doctor = getDoctorById(doctorId);
  const doctorName = getField(appt, "doctorName") || getField(doctor, "name") || `Bác sĩ #${doctorId ?? "—"}`;
  const room = getField(appt, "roomNumber") || getField(doctor, "roomNumber") || "—";
  const patientName = getField(appt, "patientName") || "—";
  const patientPhone = getField(appt, "patientPhone") || "—";
  const notes = getField(appt, "notes") || "Không có";
  const updatedAt = formatDateTime(getField(appt, "updatedAt") || getField(appt, "createdAt"));

  el("lookup-result-id").textContent = String(id);
  const badge = el("lookup-status-badge");
  badge.className = `badge ${statusInfo.badgeClass}`;
  badge.textContent = statusInfo.label;

  el("lookup-details").innerHTML = `
    <div class="detail-item"><span>Số thứ tự</span><strong>${queueNumber ? `#${escapeHtml(queueNumber)}` : "Chưa cấp"}</strong></div>
    <div class="detail-item"><span>Bệnh nhân</span><strong>${escapeHtml(patientName)}</strong></div>
    <div class="detail-item"><span>Số điện thoại</span><strong>${escapeHtml(patientPhone)}</strong></div>
    <div class="detail-item"><span>Bác sĩ / Phòng</span><strong>${escapeHtml(doctorName)} (P.${escapeHtml(room)})</strong></div>
    <div class="detail-item"><span>Cập nhật lần cuối</span><strong>${escapeHtml(updatedAt)}</strong></div>
    <div class="detail-item"><span>Ghi chú</span><strong>${escapeHtml(notes)}</strong></div>
  `;

  const canCancel = statusInfo.key !== "Cancelled" && statusInfo.key !== "Completed";
  el("btn-cancel-lookup").disabled = !canCancel;
}

function openCancelConfirm(appointmentId, onConfirmed) {
  el("confirm-message").textContent = `Bạn có chắc chắn muốn hủy lịch hẹn ${appointmentId}?`;
  state.pendingCancelCallback = onConfirmed;
  el("confirm-modal").hidden = false;
}

function closeCancelConfirm() {
  el("confirm-modal").hidden = true;
  state.pendingCancelCallback = null;
}

async function cancelAppointmentById(id) {
  try {
    await apiFetch(`/appointments/${encodeURIComponent(id)}`, { method: "DELETE" });
    showToast(`Đã hủy lịch hẹn ${id.slice(0, 8)}...`, "warning");

    if (state.latestAppointment && String(getField(state.latestAppointment, "id")).toLowerCase() === String(id).toLowerCase()) {
      state.latestAppointment.status = "Cancelled";
      renderLatestAppointment();
    }
    if (state.lookupAppointment && String(getField(state.lookupAppointment, "id")).toLowerCase() === String(id).toLowerCase()) {
      state.lookupAppointment.status = "Cancelled";
      renderLookupAppointment();
    }

    if (state.selectedDoctorId) await loadSlots(state.selectedDoctorId);
    if (state.queueDoctorId) await loadQueue(state.queueDoctorId);
  } catch (err) {
    showToast(`Hủy lịch thất bại: ${err.message}`, "danger");
  }
}

/* ==================== SIGNALR ==================== */

async function initSignalR() {
  if (!window.signalR) {
    setConnectionBadge("offline", "Ngoại tuyến (Chưa tải được SignalR)");
    addEventLog("Không tải được thư viện SignalR từ CDN. Hệ thống vẫn hoạt động với chế độ tải lại thủ công.");
    return;
  }

  if (state.hubConnection) {
    try {
      await state.hubConnection.stop();
    } catch {
      // ignore
    }
  }

  const connection = new window.signalR.HubConnectionBuilder()
    .withUrl(CONFIG.SIGNALR_HUB_URL)
    .withAutomaticReconnect([0, 2000, 5000, 10000, 20000])
    .configureLogging(window.signalR.LogLevel.Warning)
    .build();

  connection.onreconnecting(() => {
    setConnectionBadge("reconnecting", "Đang kết nối lại...");
    addEventLog("Mất kết nối SignalR, đang tự động kết nối lại...");
  });

  connection.onreconnected(async () => {
    setConnectionBadge("connected", "Đã kết nối trực tiếp");
    addEventLog("Đã kết nối lại SignalR thành công.");
    state.joinedDoctorGroup = null;
    if (state.queueDoctorId) {
      await joinDoctorGroup(state.queueDoctorId);
      await loadQueue(state.queueDoctorId);
    }
    for (const apptId of state.joinedAppointmentGroups) {
      try {
        await connection.invoke("JoinAppointmentGroup", apptId);
      } catch {
        // ignore
      }
    }
  });

  connection.onclose(() => {
    setConnectionBadge("offline", "Ngoại tuyến");
  });

  connection.on("QueueNumberAssigned", (evt) => {
    const apptId = String(getField(evt, "appointmentId") || "");
    const doctorId = Number(getField(evt, "doctorId") || 0);
    const queueNumber = getField(evt, "queueNumber");
    const patientName = getField(evt, "patientName") || "Bệnh nhân";

    addEventLog(`Cấp số #${queueNumber} cho ${patientName} (BS #${doctorId || "?"})`);
    showToast(`Đã cấp số #${queueNumber} cho ${patientName}`, "success");

    updateLocalAppointment(apptId, { queueNumber, status: "Queued" });

    if (doctorId && doctorId === Number(state.queueDoctorId)) {
      loadQueue(state.queueDoctorId);
    } else if (!doctorId && state.queueDoctorId) {
      loadQueue(state.queueDoctorId);
    }
  });

  connection.on("ServingChanged", (evt) => {
    const doctorId = Number(getField(evt, "doctorId") || 0);
    const currentNum = getField(evt, "currentServingNumber", "queueNumber");
    const apptId = String(getField(evt, "currentAppointmentId", "appointmentId") || "");

    addEventLog(`Đang gọi số #${currentNum ?? "?"} (BS #${doctorId || "?"})`);
    showToast(`Đang phục vụ số #${currentNum ?? "?"}`, "info");
    flashElement("kpi-serving-box");

    if (apptId) {
      updateLocalAppointment(apptId, { status: "Serving" });
    }
    if (!doctorId || doctorId === Number(state.queueDoctorId)) {
      loadQueue(state.queueDoctorId);
    }
  });

  connection.on("AppointmentCancelled", (evt) => {
    const apptId = String(getField(evt, "appointmentId") || "");
    const doctorId = Number(getField(evt, "doctorId") || 0);
    const queueNumber = getField(evt, "queueNumber");

    addEventLog(`Đã hủy lịch hẹn${queueNumber ? ` (#${queueNumber})` : ""} (BS #${doctorId || "?"})`);
    showToast(`Một lịch hẹn đã được hủy${queueNumber ? ` (số #${queueNumber})` : ""}.`, "warning");

    if (apptId) {
      updateLocalAppointment(apptId, { status: "Cancelled" });
    }
    if (!doctorId || doctorId === Number(state.queueDoctorId)) {
      loadQueue(state.queueDoctorId);
    }
    if (!doctorId || doctorId === Number(state.selectedDoctorId)) {
      loadSlots(state.selectedDoctorId);
    }
  });

  state.hubConnection = connection;

  try {
    setConnectionBadge("reconnecting", "Đang kết nối SignalR...");
    await connection.start();
    setConnectionBadge("connected", "Đã kết nối trực tiếp");
    addEventLog(`Đã kết nối tới ${CONFIG.SIGNALR_HUB_URL}`);

    if (state.queueDoctorId) {
      await joinDoctorGroup(state.queueDoctorId);
    }
  } catch (err) {
    setConnectionBadge("offline", "Ngoại tuyến (Hub chưa sẵn sàng)");
    addEventLog(`Không kết nối được SignalR Hub: ${err.message}`);
  }
}

async function joinDoctorGroup(doctorId) {
  const conn = state.hubConnection;
  if (!conn || conn.state !== window.signalR?.HubConnectionState.Connected) return;

  try {
    if (state.joinedDoctorGroup && Number(state.joinedDoctorGroup) !== Number(doctorId)) {
      await conn.invoke("LeaveDoctorGroup", Number(state.joinedDoctorGroup));
    }
    await conn.invoke("JoinDoctorGroup", Number(doctorId));
    state.joinedDoctorGroup = Number(doctorId);
  } catch (err) {
    addEventLog(`Không thể vào nhóm bác sĩ #${doctorId}: ${err.message}`);
  }
}

async function joinAppointmentGroup(appointmentId) {
  if (!appointmentId) return;
  state.joinedAppointmentGroups.add(appointmentId);

  const conn = state.hubConnection;
  if (!conn || conn.state !== window.signalR?.HubConnectionState.Connected) return;

  try {
    await conn.invoke("JoinAppointmentGroup", appointmentId);
  } catch {
    // non-fatal
  }
}

function updateLocalAppointment(appointmentId, patch) {
  if (!appointmentId) return;
  const target = appointmentId.toLowerCase();

  if (state.latestAppointment && String(getField(state.latestAppointment, "id") || "").toLowerCase() === target) {
    Object.assign(state.latestAppointment, patch);
    renderLatestAppointment();
    flashElement("latest-appointment-card");
  }

  if (state.lookupAppointment && String(getField(state.lookupAppointment, "id") || "").toLowerCase() === target) {
    Object.assign(state.lookupAppointment, patch);
    renderLookupAppointment();
  }
}

/* ==================== BOOTSTRAP ==================== */

function bindEvents() {
  el("btn-reload-doctors").addEventListener("click", loadDoctors);
  el("booking-form").addEventListener("submit", handleBookingSubmit);
  el("queue-doctor-select").addEventListener("change", (e) => selectQueueDoctor(Number(e.target.value)));
  el("btn-refresh-queue").addEventListener("click", () => loadQueue(state.queueDoctorId));
  el("btn-call-next").addEventListener("click", handleCallNext);
  el("lookup-form").addEventListener("submit", handleLookupSubmit);
  el("btn-reconnect").addEventListener("click", initSignalR);

  el("btn-clear-log").addEventListener("click", () => {
    state.eventLogs = [];
    el("event-log-list").innerHTML = `<li class="event-log-empty">Chưa có sự kiện nào.</li>`;
  });

  el("btn-copy-id").addEventListener("click", async () => {
    const id = el("ticket-appointment-id").textContent.trim();
    if (!id || id === "—") return;
    try {
      await navigator.clipboard.writeText(id);
      showToast("Đã sao chép mã lịch hẹn.", "info");
    } catch {
      showToast("Không thể sao chép tự động, vui lòng chọn và copy thủ công.", "warning");
    }
  });

  el("btn-track-in-lookup").addEventListener("click", () => {
    const id = getField(state.latestAppointment, "id");
    if (!id) return;
    el("lookup-id-input").value = String(id);
    lookupAppointmentById(String(id));
    el("lookup-id-input").scrollIntoView({ behavior: "smooth", block: "center" });
  });

  el("btn-cancel-latest").addEventListener("click", () => {
    const id = getField(state.latestAppointment, "id");
    if (!id) return;
    openCancelConfirm(String(id), () => cancelAppointmentById(String(id)));
  });

  el("btn-cancel-lookup").addEventListener("click", () => {
    const id = getField(state.lookupAppointment, "id");
    if (!id) return;
    openCancelConfirm(String(id), () => cancelAppointmentById(String(id)));
  });

  el("btn-modal-cancel").addEventListener("click", closeCancelConfirm);
  el("btn-modal-confirm").addEventListener("click", async () => {
    const cb = state.pendingCancelCallback;
    closeCancelConfirm();
    if (cb) await cb();
  });
  el("confirm-modal").addEventListener("click", (e) => {
    if (e.target === el("confirm-modal")) closeCancelConfirm();
  });
}

document.addEventListener("DOMContentLoaded", async () => {
  el("endpoints-info").textContent = `API: ${CONFIG.API_BASE_URL} | Hub: ${CONFIG.SIGNALR_HUB_URL}`;
  bindEvents();
  await loadDoctors();
  await initSignalR();
});
