(() => {
  "use strict";

  // ===================== CẤU HÌNH ENDPOINT =====================
  const HOST = window.location.hostname || "localhost";
  const CONFIG = {
    API_BASE_URL: `http://${HOST}:5001`,
    SIGNALR_HUB_URL: `http://${HOST}:5002/hubs/queue`,
    PAGE_SIZE: 10
  };

  // ===================== TRẠNG THÁI ỨNG DỤNG =====================
  const state = {
    activeTab: "booking",
    doctors: [],
    selectedDoctorId: null,
    selectedSlotId: null,
    queueDoctorId: null,
    joinedDoctorGroupId: null,
    joinedAppointmentIds: new Set(),
    latestAppointment: null,
    appointmentsPage: 1,
    appointmentsTotalPages: 1,
    soundEnabled: true,
    pendingCancelId: null,
    hub: null
  };

  const STATUS_META = {
    Pending: { label: "Chờ cấp số", cls: "badge-pending" },
    Queued: { label: "Đã cấp số", cls: "badge-queued" },
    Serving: { label: "Đang khám", cls: "badge-serving" },
    Completed: { label: "Hoàn tất", cls: "badge-completed" },
    Cancelled: { label: "Đã hủy", cls: "badge-cancelled" }
  };

  const $ = (id) => document.getElementById(id);

  const escapeHtml = (value) =>
    String(value ?? "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");

  const getField = (obj, ...keys) => {
    if (!obj) return undefined;
    for (const k of keys) {
      if (obj[k] !== undefined && obj[k] !== null) return obj[k];
      const pascal = k[0].toUpperCase() + k.slice(1);
      if (obj[pascal] !== undefined && obj[pascal] !== null) return obj[pascal];
    }
    return undefined;
  };

  const fmtTime = (t) => (t ? String(t).slice(0, 5) : "—");
  const fmtDateTime = (d) => {
    if (!d) return "—";
    try {
      return new Date(d).toLocaleString("vi-VN");
    } catch {
      return String(d);
    }
  };

  const statusBadgeHtml = (status) => {
    const key = String(status ?? "Pending");
    const m = STATUS_META[key] || { label: key, cls: "badge-pending" };
    return `<span class="badge ${m.cls}">${escapeHtml(m.label)}</span>`;
  };

  // ===================== TOAST & AUDIO CHIME =====================
  function toast(message, type = "info") {
    const container = $("toast-container");
    const el = document.createElement("div");
    el.className = `toast toast-${type}`;
    el.textContent = message;
    container.appendChild(el);
    setTimeout(() => {
      el.remove();
    }, 3800);
  }

  function playChime() {
    if (!state.soundEnabled) return;
    try {
      const AudioCtx = window.AudioContext || window.webkitAudioContext;
      if (!AudioCtx) return;
      const ctx = new AudioCtx();
      const now = ctx.currentTime;
      [523.25, 659.25].forEach((freq, idx) => {
        const osc = ctx.createOscillator();
        const gain = ctx.createGain();
        osc.type = "sine";
        osc.frequency.setValueAtTime(freq, now + idx * 0.16);
        gain.gain.setValueAtTime(0.08, now + idx * 0.16);
        gain.gain.exponentialRampToValueAtTime(0.001, now + idx * 0.16 + 0.35);
        osc.connect(gain);
        gain.connect(ctx.destination);
        osc.start(now + idx * 0.16);
        osc.stop(now + idx * 0.16 + 0.36);
      });
    } catch {
      // Ignore audio restrictions before user gesture.
    }
  }

  // ===================== API HELPER =====================
  async function apiFetch(path, options = {}) {
    const url = `${CONFIG.API_BASE_URL}${path}`;
    const res = await fetch(url, {
      ...options,
      headers: {
        "Content-Type": "application/json",
        ...(options.headers || {})
      }
    });

    const contentType = res.headers.get("content-type") || "";
    const data = contentType.includes("json") ? await res.json() : await res.text();

    if (!res.ok) {
      const msg = (typeof data === "object" && data?.message) || `Lỗi HTTP ${res.status}`;
      const err = new Error(msg);
      err.status = res.status;
      throw err;
    }
    return data;
  }

  // ===================== TABS =====================
  function switchTab(tabName) {
    state.activeTab = tabName;
    document.querySelectorAll(".tab-btn").forEach((btn) => {
      btn.classList.toggle("active", btn.dataset.tab === tabName);
    });
    document.querySelectorAll(".tab-panel").forEach((panel) => {
      panel.classList.toggle("active", panel.id === `tab-${tabName}`);
    });

    if (tabName === "queue" && state.queueDoctorId) loadQueue(state.queueDoctorId);
    if (tabName === "appointments") loadAppointments(state.appointmentsPage);
    if (tabName === "admin") loadStats();
  }

  // ===================== DOCTORS & SLOTS =====================
  async function loadDoctors() {
    try {
      const doctors = await apiFetch("/doctors");
      state.doctors = Array.isArray(doctors) ? doctors : [];
      $("global-alert").hidden = true;

      renderDoctorCards();
      renderDoctorSelects();

      if (state.doctors.length > 0) {
        if (!state.selectedDoctorId || !state.doctors.some((d) => d.id === state.selectedDoctorId)) {
          await selectBookingDoctor(state.doctors[0].id);
        } else {
          await loadSlots(state.selectedDoctorId);
        }

        if (!state.queueDoctorId || !state.doctors.some((d) => d.id === state.queueDoctorId)) {
          await selectQueueDoctor(state.doctors[0].id);
        }
      }
    } catch (err) {
      $("global-alert").textContent = `Không thể kết nối Appointment API (${CONFIG.API_BASE_URL}): ${err.message}`;
      $("global-alert").hidden = false;
      $("doctor-list").innerHTML = `<div class="placeholder">Không tải được danh sách bác sĩ.</div>`;
    }
  }

  function renderDoctorCards() {
    const container = $("doctor-list");
    if (state.doctors.length === 0) {
      container.innerHTML = `<div class="placeholder">Chưa có bác sĩ nào đang hoạt động.</div>`;
      return;
    }

    container.innerHTML = state.doctors
      .map(
        (d) => `
      <button type="button" class="doctor-card ${d.id === state.selectedDoctorId ? "selected" : ""}" data-doctor-id="${d.id}">
        <div class="doctor-name">${escapeHtml(d.name)}</div>
        <div class="doctor-meta">${escapeHtml(d.specialty)}</div>
        <span class="doctor-room">Phòng ${escapeHtml(d.roomNumber)}</span>
      </button>`
      )
      .join("");

    container.querySelectorAll(".doctor-card").forEach((btn) => {
      btn.addEventListener("click", () => selectBookingDoctor(Number(btn.dataset.doctorId)));
    });
  }

  function renderDoctorSelects() {
    const qSel = $("queue-doctor-select");
    const fSel = $("filter-doctor");
    const prevQ = Number(qSel.value) || state.queueDoctorId;
    const prevF = fSel.value;

    const options = state.doctors
      .map((d) => `<option value="${d.id}">${escapeHtml(d.name)} — ${escapeHtml(d.specialty)} (${escapeHtml(d.roomNumber)})</option>`)
      .join("");

    qSel.innerHTML = options || `<option value="">— Không có bác sĩ —</option>`;
    fSel.innerHTML = `<option value="">Tất cả bác sĩ</option>` + options;

    if (prevQ && state.doctors.some((d) => d.id === prevQ)) qSel.value = String(prevQ);
    if (prevF) fSel.value = prevF;
  }

  async function selectBookingDoctor(doctorId) {
    state.selectedDoctorId = doctorId;
    state.selectedSlotId = null;
    renderDoctorCards();
    await loadSlots(doctorId);
  }

  async function loadSlots(doctorId) {
    const container = $("slot-list");
    container.innerHTML = `<div class="placeholder">Đang tải khung giờ...</div>`;
    try {
      const slots = await apiFetch(`/doctors/${doctorId}/slots`);
      if (!Array.isArray(slots) || slots.length === 0) {
        container.innerHTML = `<div class="placeholder">Không có khung giờ nào trong ngày hôm nay.</div>`;
        $("slot-hint").textContent = "";
        return;
      }

      const availableCount = slots.filter((s) => s.isAvailable).length;
      $("slot-hint").textContent = `${availableCount}/${slots.length} khung còn chỗ`;

      container.innerHTML = slots
        .map((s) => {
          const remain = Math.max(0, s.maxCapacity - s.bookedCount);
          const disabled = !s.isAvailable || remain <= 0;
          return `
          <button type="button" class="slot-btn ${s.id === state.selectedSlotId ? "selected" : ""}" data-slot-id="${s.id}" ${disabled ? "disabled" : ""}>
            <div class="slot-time">${fmtTime(s.startTime)} – ${fmtTime(s.endTime)}</div>
            <div class="slot-cap">${disabled ? "Đã đầy" : `Còn ${remain}/${s.maxCapacity} chỗ`}</div>
          </button>`;
        })
        .join("");

      container.querySelectorAll(".slot-btn:not(:disabled)").forEach((btn) => {
        btn.addEventListener("click", () => {
          state.selectedSlotId = Number(btn.dataset.slotId);
          container.querySelectorAll(".slot-btn").forEach((b) => b.classList.remove("selected"));
          btn.classList.add("selected");
        });
      });
    } catch (err) {
      container.innerHTML = `<div class="placeholder">Lỗi tải khung giờ: ${escapeHtml(err.message)}</div>`;
    }
  }

  // ===================== BOOKING =====================
  async function submitBooking(e) {
    e.preventDefault();
    const errBox = $("booking-error");
    errBox.hidden = true;

    const patientName = $("patient-name").value.trim();
    const patientPhone = $("patient-phone").value.trim();
    const notes = $("patient-notes").value.trim();

    if (!state.selectedDoctorId) return showInlineError(errBox, "Vui lòng chọn bác sĩ khám.");
    if (!state.selectedSlotId) return showInlineError(errBox, "Vui lòng chọn khung giờ khám còn trống.");
    if (!patientName) return showInlineError(errBox, "Vui lòng nhập họ và tên bệnh nhân.");
    if (!patientPhone) return showInlineError(errBox, "Vui lòng nhập số điện thoại liên hệ.");

    const btn = $("btn-submit-booking");
    btn.disabled = true;
    btn.textContent = "Đang gửi yêu cầu...";

    try {
      const appt = await apiFetch("/appointments", {
        method: "POST",
        body: JSON.stringify({
          patientName,
          patientPhone,
          doctorId: state.selectedDoctorId,
          timeSlotId: state.selectedSlotId,
          notes: notes || null
        })
      });

      state.latestAppointment = appt;
      renderLatestTicket(appt);
      await joinAppointmentGroup(appt.id);
      await selectQueueDoctor(appt.doctorId);
      await loadSlots(state.selectedDoctorId);

      $("booking-form").reset();
      state.selectedSlotId = null;
      toast("Đặt lịch thành công! Hệ thống đang cấp số thứ tự qua RabbitMQ...", "success");
    } catch (err) {
      showInlineError(errBox, err.message);
    } finally {
      btn.disabled = false;
      btn.textContent = "Xác nhận đặt lịch khám";
    }
  }

  function showInlineError(el, msg) {
    el.textContent = msg;
    el.hidden = false;
  }

  function renderLatestTicket(appt) {
    if (!appt) return;
    $("latest-appointment-card").hidden = false;
    $("ticket-appointment-id").textContent = appt.id;
    $("ticket-queue-number").textContent = appt.queueNumber ? `#${appt.queueNumber}` : "…";

    const st = STATUS_META[appt.status] || { label: appt.status, cls: "badge-pending" };
    const badge = $("ticket-status-badge");
    badge.className = `badge ${st.cls}`;
    badge.textContent = st.label;

    $("ticket-details").innerHTML = `
      <div class="detail-item"><strong>Bệnh nhân</strong>${escapeHtml(appt.patientName)}</div>
      <div class="detail-item"><strong>Số điện thoại</strong>${escapeHtml(appt.patientPhone)}</div>
      <div class="detail-item"><strong>Bác sĩ</strong>${escapeHtml(appt.doctorName)}</div>
      <div class="detail-item"><strong>Phòng / Chuyên khoa</strong>${escapeHtml(appt.roomNumber)} — ${escapeHtml(appt.specialty)}</div>
      <div class="detail-item"><strong>Khung giờ</strong>${fmtTime(appt.startTime)} – ${fmtTime(appt.endTime)}</div>
      <div class="detail-item"><strong>Ghi chú</strong>${escapeHtml(appt.notes || "Không có")}</div>
    `;

    $("btn-cancel-latest").disabled = appt.status === "Cancelled" || appt.status === "Completed";
  }

  // ===================== QUEUE BOARD =====================
  async function selectQueueDoctor(doctorId) {
    const prev = state.queueDoctorId;
    state.queueDoctorId = doctorId;
    $("queue-doctor-select").value = String(doctorId);

    if (prev && prev !== doctorId) await leaveDoctorGroup(prev);
    await joinDoctorGroup(doctorId);
    await loadQueue(doctorId);
  }

  async function loadQueue(doctorId) {
    if (!doctorId) return;
    try {
      const q = await apiFetch(`/queues/${doctorId}`);
      renderQueue(q);
    } catch (err) {
      toast(`Lỗi tải hàng đợi: ${err.message}`, "error");
    }
  }

  function renderQueue(q) {
    const servingEntry = (q.entries || []).find((e) => e.status === "Serving");
    $("kpi-serving-number").textContent = q.currentServingNumber > 0 ? `#${q.currentServingNumber}` : "—";
    $("kpi-serving-patient").textContent = servingEntry ? servingEntry.patientName : "Chưa có bệnh nhân";
    $("kpi-waiting-count").textContent = String(q.totalWaiting ?? 0);
    $("kpi-last-issued").textContent = String(q.lastIssuedNumber ?? 0);
    $("kpi-room-info").textContent = `Phòng ${q.roomNumber} — ${q.specialty}`;
    $("queue-updated-at").textContent = `Cập nhật: ${fmtDateTime(q.updatedAt)}`;

    const tbody = $("queue-table-body");
    if (!q.entries || q.entries.length === 0) {
      tbody.innerHTML = `<tr><td colspan="5" class="empty-cell">Hiện không có bệnh nhân nào trong hàng đợi.</td></tr>`;
      return;
    }

    tbody.innerHTML = q.entries
      .map(
        (e) => `
      <tr class="${e.status === "Serving" ? "row-serving" : ""}">
        <td><span class="num-pill">${e.queueNumber ? e.queueNumber : "…"}</span></td>
        <td>
          <div><strong>${escapeHtml(e.patientName)}</strong></div>
          <div class="sub-text">${escapeHtml(e.patientPhone)}</div>
        </td>
        <td>${fmtTime(e.startTime)} – ${fmtTime(e.endTime)}</td>
        <td>${statusBadgeHtml(e.status)}</td>
        <td>${escapeHtml(e.notes || "—")}</td>
      </tr>`
      )
      .join("");
  }

  async function queueAction(action, label) {
    if (!state.queueDoctorId) return;
    try {
      const q = await apiFetch(`/queues/${state.queueDoctorId}/${action}`, { method: "POST" });
      renderQueue(q);
      if (action === "next" || action === "recall") {
        pulseServingBox();
        playChime();
      }
      toast(`${label} thành công!`, "success");
      if (state.activeTab === "admin") loadStats();
    } catch (err) {
      toast(err.message, "error");
    }
  }

  function pulseServingBox() {
    const box = $("kpi-serving-box");
    box.classList.remove("pulse");
    void box.offsetWidth;
    box.classList.add("pulse");
  }

  // ===================== APPOINTMENTS LIST / FILTER / RETRY =====================
  async function loadAppointments(page = 1) {
    state.appointmentsPage = Math.max(1, page);
    const params = new URLSearchParams({
      page: String(state.appointmentsPage),
      pageSize: String(CONFIG.PAGE_SIZE)
    });

    const search = $("filter-search").value.trim();
    const doctorId = $("filter-doctor").value;
    const status = $("filter-status").value;

    if (search) params.set("search", search);
    if (doctorId) params.set("doctorId", doctorId);
    if (status) params.set("status", status);

    const tbody = $("appointments-table-body");
    try {
      const res = await apiFetch(`/appointments?${params.toString()}`);
      state.appointmentsTotalPages = Math.max(1, res.totalPages || 1);
      $("appointments-summary").textContent = `Tổng cộng ${res.totalCount} lịch hẹn`;
      $("page-indicator").textContent = `${res.page} / ${state.appointmentsTotalPages}`;
      $("btn-prev-page").disabled = res.page <= 1;
      $("btn-next-page").disabled = res.page >= state.appointmentsTotalPages;

      if (!res.items || res.items.length === 0) {
        tbody.innerHTML = `<tr><td colspan="6" class="empty-cell">Không tìm thấy lịch hẹn phù hợp.</td></tr>`;
        return;
      }

      tbody.innerHTML = res.items
        .map((a) => {
          const canCancel = a.status !== "Cancelled" && a.status !== "Completed";
          const canRetry = a.status === "Pending";
          return `
          <tr>
            <td><span class="num-pill">${a.queueNumber ? a.queueNumber : "—"}</span></td>
            <td>
              <div><strong>${escapeHtml(a.patientName)}</strong></div>
              <div class="sub-text">${escapeHtml(a.patientPhone)} • <code>${escapeHtml(String(a.id).slice(0, 8))}…</code></div>
            </td>
            <td>
              <div>${escapeHtml(a.doctorName)}</div>
              <div class="sub-text">Phòng ${escapeHtml(a.roomNumber)} — ${escapeHtml(a.specialty)}</div>
            </td>
            <td>${fmtTime(a.startTime)} – ${fmtTime(a.endTime)}</td>
            <td>${statusBadgeHtml(a.status)}</td>
            <td>
              <div class="btn-group">
                ${canRetry ? `<button type="button" class="btn btn-outline btn-xs" data-retry-id="${a.id}">Cấp số lại</button>` : ""}
                ${canCancel ? `<button type="button" class="btn btn-danger-outline btn-xs" data-cancel-id="${a.id}">Hủy</button>` : `<span class="sub-text">—</span>`}
              </div>
            </td>
          </tr>`;
        })
        .join("");

      tbody.querySelectorAll("[data-cancel-id]").forEach((btn) => {
        btn.addEventListener("click", () => openCancelModal(btn.dataset.cancelId));
      });
      tbody.querySelectorAll("[data-retry-id]").forEach((btn) => {
        btn.addEventListener("click", () => retryQueueRequest(btn.dataset.retryId));
      });
    } catch (err) {
      tbody.innerHTML = `<tr><td colspan="6" class="empty-cell">Lỗi tải danh sách: ${escapeHtml(err.message)}</td></tr>`;
    }
  }

  async function retryQueueRequest(id) {
    try {
      await apiFetch(`/appointments/${id}/retry-queue`, { method: "POST" });
      toast("Đã gửi lại yêu cầu cấp số vào RabbitMQ!", "success");
      setTimeout(() => loadAppointments(state.appointmentsPage), 1200);
    } catch (err) {
      toast(err.message, "error");
    }
  }

  // ===================== CANCEL MODAL =====================
  function openCancelModal(id) {
    state.pendingCancelId = id;
    $("confirm-modal-message").textContent = `Bạn có chắc chắn muốn hủy lịch hẹn ${id}?`;
    $("confirm-modal").hidden = false;
  }

  function closeCancelModal() {
    state.pendingCancelId = null;
    $("confirm-modal").hidden = true;
  }

  async function confirmCancel() {
    const id = state.pendingCancelId;
    if (!id) return;
    closeCancelModal();
    try {
      const updated = await apiFetch(`/appointments/${id}`, { method: "DELETE" });
      toast("Đã hủy lịch hẹn thành công.", "success");

      if (state.latestAppointment && state.latestAppointment.id === id) {
        state.latestAppointment = updated;
        renderLatestTicket(updated);
      }
      if (state.queueDoctorId) loadQueue(state.queueDoctorId);
      if (state.selectedDoctorId) loadSlots(state.selectedDoctorId);
      if (state.activeTab === "appointments") loadAppointments(state.appointmentsPage);
      if (state.activeTab === "admin") loadStats();
    } catch (err) {
      toast(err.message, "error");
    }
  }

  // ===================== ADMIN & STATS =====================
  async function loadStats() {
    try {
      const data = await apiFetch("/stats/overview");
      $("stat-doctors").textContent = String(data.totalDoctors ?? 0);
      $("stat-total").textContent = String(data.totalAppointments ?? 0);
      $("stat-queued").textContent = String(data.queuedCount ?? 0);
      $("stat-serving").textContent = String(data.servingCount ?? 0);
      $("stat-completed").textContent = String(data.completedCount ?? 0);
      $("stat-util").textContent = `${data.overallUtilizationPercent ?? 0}%`;

      const tbody = $("stats-table-body");
      tbody.innerHTML = (data.doctorStats || [])
        .map(
          (s) => `
        <tr>
          <td><strong>${escapeHtml(s.doctorName)}</strong></td>
          <td>${escapeHtml(s.specialty)}</td>
          <td><span class="doctor-room">${escapeHtml(s.roomNumber)}</span></td>
          <td><strong>${s.currentServingNumber > 0 ? `#${s.currentServingNumber}` : "—"}</strong></td>
          <td>${s.queuedCount}</td>
          <td>${s.completedCount}</td>
          <td>${s.cancelledCount}</td>
          <td>
            <div class="progress-wrap">
              <div class="progress-track"><div class="progress-fill" style="width:${Math.min(100, s.utilizationPercent || 0)}%"></div></div>
              <span class="sub-text">${s.totalBookedSlots}/${s.totalSlotCapacity} (${s.utilizationPercent || 0}%)</span>
            </div>
          </td>
        </tr>`
        )
        .join("");
    } catch (err) {
      toast(`Lỗi tải thống kê: ${err.message}`, "error");
    }
  }

  async function submitCreateDoctor(e) {
    e.preventDefault();
    const errBox = $("create-doctor-error");
    errBox.hidden = true;

    const name = $("new-doctor-name").value.trim();
    const specialty = $("new-doctor-specialty").value.trim();
    const roomNumber = $("new-doctor-room").value.trim();

    if (!name || !specialty || !roomNumber) {
      return showInlineError(errBox, "Vui lòng nhập đầy đủ tên bác sĩ, chuyên khoa và số phòng.");
    }

    try {
      await apiFetch("/doctors", {
        method: "POST",
        body: JSON.stringify({ name, specialty, roomNumber, generateDefaultSlotsToday: true })
      });
      $("create-doctor-form").reset();
      toast(`Đã thêm ${name} (Phòng ${roomNumber}) kèm 6 khung giờ hôm nay!`, "success");
      await loadDoctors();
      await loadStats();
    } catch (err) {
      showInlineError(errBox, err.message);
    }
  }

  // ===================== SIGNALR REAL-TIME =====================
  function setSignalRStatus(statusClass, text, showReconnect = false) {
    const badge = $("signalr-status");
    badge.className = `conn-badge ${statusClass}`;
    $("signalr-status-text").textContent = text;
    $("btn-reconnect").hidden = !showReconnect;
  }

  function addEventLog(text) {
    const list = $("event-log-list");
    const empty = list.querySelector(".event-log-empty");
    if (empty) empty.remove();
    const li = document.createElement("li");
    li.textContent = `[${new Date().toLocaleTimeString("vi-VN")}] ${text}`;
    list.prepend(li);
    while (list.children.length > 25) list.lastChild.remove();
  }

  async function joinDoctorGroup(doctorId) {
    if (!state.hub || state.hub.state !== signalR.HubConnectionState.Connected) return;
    try {
      await state.hub.invoke("JoinDoctorGroup", Number(doctorId));
      state.joinedDoctorGroupId = Number(doctorId);
    } catch {
      // Ignore transient group join failures.
    }
  }

  async function leaveDoctorGroup(doctorId) {
    if (!state.hub || state.hub.state !== signalR.HubConnectionState.Connected) return;
    try {
      await state.hub.invoke("LeaveDoctorGroup", Number(doctorId));
    } catch {
      // Ignore.
    }
  }

  async function joinAppointmentGroup(appointmentId) {
    state.joinedAppointmentIds.add(appointmentId);
    if (!state.hub || state.hub.state !== signalR.HubConnectionState.Connected) return;
    try {
      await state.hub.invoke("JoinAppointmentGroup", appointmentId);
    } catch {
      // Ignore.
    }
  }

  async function initSignalR() {
    if (typeof signalR === "undefined") {
      setSignalRStatus("conn-offline", "SignalR Offline (CDN)", true);
      return;
    }

    const hub = new signalR.HubConnectionBuilder()
      .withUrl(CONFIG.SIGNALR_HUB_URL)
      .withAutomaticReconnect([0, 2000, 5000, 10000])
      .build();

    state.hub = hub;

    hub.onreconnecting(() => setSignalRStatus("conn-reconnecting", "Đang kết nối lại..."));
    hub.onreconnected(async () => {
      setSignalRStatus("conn-connected", "Đã kết nối SignalR");
      if (state.queueDoctorId) await joinDoctorGroup(state.queueDoctorId);
      for (const id of state.joinedAppointmentIds) await joinAppointmentGroup(id);
    });
    hub.onclose(() => setSignalRStatus("conn-offline", "Mất kết nối SignalR", true));

    hub.on("QueueNumberAssigned", (evt) => {
      const doctorId = Number(getField(evt, "doctorId"));
      const apptId = getField(evt, "appointmentId");
      const queueNo = getField(evt, "queueNumber");
      const patientName = getField(evt, "patientName") || "Bệnh nhân";

      addEventLog(`Cấp số #${queueNo} cho ${patientName} (BS #${doctorId})`);
      if (state.latestAppointment && apptId === state.latestAppointment.id) {
        state.latestAppointment.queueNumber = queueNo;
        state.latestAppointment.status = "Queued";
        renderLatestTicket(state.latestAppointment);
        toast(`Bạn đã được cấp số thứ tự #${queueNo}!`, "success");
      }
      if (doctorId === state.queueDoctorId) loadQueue(doctorId);
      if (state.activeTab === "appointments") loadAppointments(state.appointmentsPage);
      if (state.activeTab === "admin") loadStats();
    });

    hub.on("ServingChanged", (evt) => {
      const doctorId = Number(getField(evt, "doctorId"));
      const servingNo = Number(getField(evt, "currentServingNumber") ?? 0);
      const apptId = getField(evt, "currentAppointmentId", "appointmentId");
      const patientName = getField(evt, "currentPatientName");

      addEventLog(
        servingNo > 0
          ? `Gọi số #${servingNo} — ${patientName || ""} (BS #${doctorId})`
          : `Kết thúc lượt phục vụ (BS #${doctorId})`
      );

      if (servingNo > 0) {
        pulseServingBox();
        playChime();
      }
      if (state.latestAppointment && apptId && apptId === state.latestAppointment.id) {
        state.latestAppointment.status = "Serving";
        renderLatestTicket(state.latestAppointment);
        toast(`Mời bạn vào khám — Số #${servingNo}!`, "info");
      }
      if (doctorId === state.queueDoctorId) loadQueue(doctorId);
      if (state.activeTab === "appointments") loadAppointments(state.appointmentsPage);
      if (state.activeTab === "admin") loadStats();
    });

    hub.on("AppointmentCancelled", (evt) => {
      const doctorId = Number(getField(evt, "doctorId"));
      const apptId = getField(evt, "appointmentId");
      const patientName = getField(evt, "patientName") || "Bệnh nhân";
      const queueNo = getField(evt, "queueNumber");

      addEventLog(`Hủy lịch ${queueNo ? `#${queueNo} ` : ""}(${patientName}, BS #${doctorId})`);
      if (state.latestAppointment && apptId === state.latestAppointment.id) {
        state.latestAppointment.status = "Cancelled";
        renderLatestTicket(state.latestAppointment);
      }
      if (doctorId === state.queueDoctorId) loadQueue(doctorId);
      if (state.selectedDoctorId === doctorId) loadSlots(doctorId);
      if (state.activeTab === "appointments") loadAppointments(state.appointmentsPage);
      if (state.activeTab === "admin") loadStats();
    });

    try {
      await hub.start();
      setSignalRStatus("conn-connected", "Đã kết nối SignalR");
      if (state.queueDoctorId) await joinDoctorGroup(state.queueDoctorId);
    } catch {
      setSignalRStatus("conn-offline", "Không kết nối được SignalR", true);
    }
  }

  // ===================== BOOTSTRAP =====================
  function bindEvents() {
    document.querySelectorAll(".tab-btn").forEach((btn) => {
      btn.addEventListener("click", () => switchTab(btn.dataset.tab));
    });

    $("btn-reload-doctors").addEventListener("click", loadDoctors);
    $("booking-form").addEventListener("submit", submitBooking);
    $("btn-copy-id").addEventListener("click", async () => {
      const id = $("ticket-appointment-id").textContent;
      try {
        await navigator.clipboard.writeText(id);
        toast("Đã sao chép mã lịch hẹn!", "success");
      } catch {
        toast("Không thể sao chép tự động.", "error");
      }
    });
    $("btn-go-queue-tab").addEventListener("click", () => switchTab("queue"));
    $("btn-cancel-latest").addEventListener("click", () => {
      if (state.latestAppointment) openCancelModal(state.latestAppointment.id);
    });

    $("queue-doctor-select").addEventListener("change", (e) => {
      const id = Number(e.target.value);
      if (id) selectQueueDoctor(id);
    });
    $("btn-refresh-queue").addEventListener("click", () => loadQueue(state.queueDoctorId));
    $("btn-call-next").addEventListener("click", () => queueAction("next", "Gọi số tiếp theo"));
    $("btn-recall").addEventListener("click", () => queueAction("recall", "Gọi lại bệnh nhân"));
    $("btn-complete-serving").addEventListener("click", () => queueAction("complete", "Hoàn tất lượt khám"));
    $("btn-tv-mode").addEventListener("click", () => {
      const board = $("queue-board-container");
      const active = board.classList.toggle("tv-mode");
      $("btn-tv-mode").textContent = active ? "✕ Thoát TV" : "🖥 Chế độ TV";
    });
    $("btn-clear-log").addEventListener("click", () => {
      $("event-log-list").innerHTML = `<li class="event-log-empty">Chưa có sự kiện nào.</li>`;
    });

    $("filter-form").addEventListener("submit", (e) => {
      e.preventDefault();
      loadAppointments(1);
    });
    $("btn-refresh-appointments").addEventListener("click", () => loadAppointments(state.appointmentsPage));
    $("btn-prev-page").addEventListener("click", () => loadAppointments(state.appointmentsPage - 1));
    $("btn-next-page").addEventListener("click", () => loadAppointments(state.appointmentsPage + 1));

    $("btn-refresh-stats").addEventListener("click", loadStats);
    $("create-doctor-form").addEventListener("submit", submitCreateDoctor);

    $("btn-sound-toggle").addEventListener("click", () => {
      state.soundEnabled = !state.soundEnabled;
      $("btn-sound-toggle").textContent = state.soundEnabled ? "🔊 Âm báo: Bật" : "🔇 Âm báo: Tắt";
    });
    $("btn-reconnect").addEventListener("click", initSignalR);

    $("btn-modal-close").addEventListener("click", closeCancelModal);
    $("btn-modal-confirm").addEventListener("click", confirmCancel);
  }

  document.addEventListener("DOMContentLoaded", async () => {
    $("endpoints-info").textContent = `API: ${CONFIG.API_BASE_URL} | Hub: ${CONFIG.SIGNALR_HUB_URL}`;
    bindEvents();
    await loadDoctors();
    await initSignalR();
  });
})();
