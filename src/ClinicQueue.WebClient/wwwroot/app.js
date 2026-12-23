(() => {
  "use strict";

  const HOST = window.location.hostname || "localhost";
  const CONFIG = {
    API_BASE_URL: `http://${HOST}:5001`,
    SIGNALR_HUB_URL: `http://${HOST}:5002/hubs/queue`,
    PAGE_SIZE: 10,
    TOKEN_KEY: "clinicqueue_token"
  };

  const state = {
    token: localStorage.getItem(CONFIG.TOKEN_KEY) || null,
    user: null,
    guestMode: false,
    activeView: "booking",
    doctors: [],
    selectedDoctorId: null,
    selectedSlotId: null,
    queueDoctorId: null,
    latestAppointment: null,
    joinedAppointmentIds: new Set(),
    appointmentsPage: 1,
    appointmentsTotalPages: 1,
    soundEnabled: true,
    pendingCancelId: null,
    hub: null
  };

  const STATUS_META = {
    Pending: { label: "Chờ cấp số", cls: "tag-pending" },
    Queued: { label: "Đã cấp số", cls: "tag-queued" },
    Serving: { label: "Đang khám", cls: "tag-serving" },
    Completed: { label: "Hoàn tất", cls: "tag-completed" },
    Cancelled: { label: "Đã hủy", cls: "tag-cancelled" }
  };

  const ROLE_LABEL = {
    Patient: "Bệnh nhân",
    Doctor: "Bác sĩ",
    Admin: "Quản trị viên"
  };

  const VIEW_TITLES = {
    booking: "Đặt lịch khám bệnh",
    "my-appointments": "Lịch hẹn của tôi",
    queue: "Hàng đợi trực tiếp",
    appointments: "Quản lý lịch hẹn",
    admin: "Báo cáo & Phòng khám"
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
  const fmtDateTime = (d) => (d ? new Date(d).toLocaleString("vi-VN") : "—");
  const statusTag = (st) => {
    const m = STATUS_META[st] || { label: st, cls: "tag-pending" };
    return `<span class="tag ${m.cls}">${escapeHtml(m.label)}</span>`;
  };

  function toast(msg, type = "info") {
    const el = document.createElement("div");
    el.className = `toast ${type === "success" ? "toast-success" : type === "error" ? "toast-error" : ""}`;
    el.textContent = msg;
    $("toast-container").appendChild(el);
    setTimeout(() => el.remove(), 3500);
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
        gain.gain.setValueAtTime(0.07, now + idx * 0.16);
        gain.gain.exponentialRampToValueAtTime(0.001, now + idx * 0.16 + 0.3);
        osc.connect(gain);
        gain.connect(ctx.destination);
        osc.start(now + idx * 0.16);
        osc.stop(now + idx * 0.16 + 0.32);
      });
    } catch {
      // Ignored before user gesture.
    }
  }

  async function apiFetch(path, options = {}) {
    const headers = {
      "Content-Type": "application/json",
      ...(options.headers || {})
    };
    if (state.token) {
      headers.Authorization = `Bearer ${state.token}`;
    }

    const res = await fetch(`${CONFIG.API_BASE_URL}${path}`, { ...options, headers });
    const ct = res.headers.get("content-type") || "";
    const data = ct.includes("json") ? await res.json() : await res.text();

    if (!res.ok) {
      const msg = (typeof data === "object" && data?.message) || `Lỗi HTTP ${res.status}`;
      const err = new Error(msg);
      err.status = res.status;
      throw err;
    }
    return data;
  }

  // ===================== AUTH =====================
  function setAuthTab(tab) {
    const isLogin = tab === "login";
    $("auth-tab-login").classList.toggle("active", isLogin);
    $("auth-tab-register").classList.toggle("active", !isLogin);
    $("login-form").hidden = !isLogin;
    $("register-form").hidden = isLogin;
    $("login-error").hidden = true;
    $("register-error").hidden = true;
  }

  async function handleLogin(e) {
    e.preventDefault();
    const errBox = $("login-error");
    errBox.hidden = true;

    const email = $("login-email").value.trim();
    const password = $("login-password").value;
    if (!email || !password) {
      errBox.textContent = "Vui lòng nhập email và mật khẩu.";
      errBox.hidden = false;
      return;
    }

    const btn = $("btn-login-submit");
    btn.disabled = true;
    try {
      const res = await apiFetch("/auth/login", {
        method: "POST",
        body: JSON.stringify({ email, password })
      });
      applySession(res.token, res.user);
      await enterApp();
      toast(`Chào mừng ${res.user.fullName}.`, "success");
    } catch (err) {
      errBox.textContent = err.message;
      errBox.hidden = false;
    } finally {
      btn.disabled = false;
    }
  }

  async function handleRegister(e) {
    e.preventDefault();
    const errBox = $("register-error");
    errBox.hidden = true;

    const fullName = $("reg-name").value.trim();
    const phone = $("reg-phone").value.trim();
    const email = $("reg-email").value.trim();
    const password = $("reg-password").value;

    if (!fullName || !phone || !email || !password) {
      errBox.textContent = "Vui lòng nhập đầy đủ các trường thông tin.";
      errBox.hidden = false;
      return;
    }

    const btn = $("btn-register-submit");
    btn.disabled = true;
    try {
      const res = await apiFetch("/auth/register", {
        method: "POST",
        body: JSON.stringify({ fullName, phone, email, password })
      });
      applySession(res.token, res.user);
      await enterApp();
      toast("Đăng ký tài khoản thành công.", "success");
    } catch (err) {
      errBox.textContent = err.message;
      errBox.hidden = false;
    } finally {
      btn.disabled = false;
    }
  }

  function applySession(token, user) {
    state.token = token;
    state.user = user;
    state.guestMode = false;
    localStorage.setItem(CONFIG.TOKEN_KEY, token);
  }

  function clearSession() {
    state.token = null;
    state.user = null;
    state.guestMode = false;
    localStorage.removeItem(CONFIG.TOKEN_KEY);
    $("app-shell").hidden = true;
    $("auth-screen").hidden = false;
  }

  function updateRoleUI() {
    const role = state.user?.role || "Guest";
    const isStaff = role === "Doctor" || role === "Admin";
    const isAdmin = role === "Admin";
    const isLoggedIn = Boolean(state.user);

    $("user-name").textContent = state.user ? state.user.fullName : "Khách xem bảng gọi số";
    $("user-role").textContent = state.user ? (ROLE_LABEL[role] || role) : "Chế độ công khai";
    $("user-avatar").textContent = state.user
      ? state.user.fullName.trim().split(/\s+/).slice(-1)[0].charAt(0).toUpperCase()
      : "K";
    $("btn-auth-action").textContent = isLoggedIn ? "Đăng xuất" : "Đăng nhập";

    $("nav-my-appointments").hidden = !isLoggedIn;
    $("nav-all-appointments").hidden = !isStaff;
    $("nav-admin").hidden = !isAdmin;
    $("queue-staff-controls").hidden = !isStaff;

    if (state.user) {
      if (!$("patient-name").value) $("patient-name").value = state.user.fullName;
      if (!$("patient-phone").value) $("patient-phone").value = state.user.phone;
    }
  }

  async function enterApp(defaultView) {
    $("auth-screen").hidden = true;
    $("app-shell").hidden = false;
    updateRoleUI();

    const target = defaultView || (state.user?.role === "Doctor" ? "queue" : state.user?.role === "Admin" ? "admin" : "booking");
    switchView(target);

    await loadDoctors();
    if (!state.hub) await initSignalR();
  }

  // ===================== NAVIGATION =====================
  function switchView(viewName) {
    state.activeView = viewName;
    $("page-title").textContent = VIEW_TITLES[viewName] || "Phòng khám";

    document.querySelectorAll(".nav-item").forEach((b) => {
      b.classList.toggle("active", b.dataset.view === viewName);
    });
    document.querySelectorAll(".view-panel").forEach((p) => {
      p.classList.toggle("active", p.id === `view-${viewName}`);
    });

    if (viewName === "my-appointments") loadMyAppointments();
    if (viewName === "queue" && state.queueDoctorId) loadQueue(state.queueDoctorId);
    if (viewName === "appointments") loadAppointments(state.appointmentsPage);
    if (viewName === "admin") loadStats();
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
        const preferredQueueDoc = state.user?.doctorId && state.doctors.some((d) => d.id === state.user.doctorId)
          ? state.user.doctorId
          : state.doctors[0].id;
        if (!state.queueDoctorId || !state.doctors.some((d) => d.id === state.queueDoctorId)) {
          await selectQueueDoctor(preferredQueueDoc);
        }
      }
    } catch (err) {
      $("global-alert").textContent = `Không thể kết nối máy chủ API (${CONFIG.API_BASE_URL}): ${err.message}`;
      $("global-alert").hidden = false;
    }
  }

  function renderDoctorCards() {
    const el = $("doctor-list");
    if (state.doctors.length === 0) {
      el.innerHTML = `<div class="empty-box">Chưa có bác sĩ hoạt động.</div>`;
      return;
    }
    el.innerHTML = state.doctors
      .map(
        (d) => `
      <button type="button" class="doctor-card ${d.id === state.selectedDoctorId ? "selected" : ""}" data-doc="${d.id}">
        <div class="doctor-name">${escapeHtml(d.name)}</div>
        <div class="doctor-meta">${escapeHtml(d.specialty)}</div>
        <span class="room-tag">Phòng ${escapeHtml(d.roomNumber)}</span>
      </button>`
      )
      .join("");

    el.querySelectorAll("[data-doc]").forEach((btn) => {
      btn.addEventListener("click", () => selectBookingDoctor(Number(btn.dataset.doc)));
    });
  }

  function renderDoctorSelects() {
    const opts = state.doctors
      .map((d) => `<option value="${d.id}">${escapeHtml(d.name)} — ${escapeHtml(d.specialty)} (${escapeHtml(d.roomNumber)})</option>`)
      .join("");
    $("queue-doctor-select").innerHTML = opts;
    $("filter-doctor").innerHTML = `<option value="">Tất cả bác sĩ</option>` + opts;
    if ($("slot-doctor-select")) $("slot-doctor-select").innerHTML = opts;
    if (state.queueDoctorId) $("queue-doctor-select").value = String(state.queueDoctorId);
  }

  async function selectBookingDoctor(id) {
    state.selectedDoctorId = id;
    state.selectedSlotId = null;
    renderDoctorCards();
    await loadSlots(id);
  }

  async function loadSlots(doctorId) {
    const el = $("slot-list");
    el.innerHTML = `<div class="empty-box">Đang tải khung giờ...</div>`;
    try {
      const slots = await apiFetch(`/doctors/${doctorId}/slots`);
      if (!Array.isArray(slots) || slots.length === 0) {
        el.innerHTML = `<div class="empty-box">Không có khung giờ hôm nay.</div>`;
        $("slot-hint").textContent = "";
        return;
      }
      const openCount = slots.filter((s) => s.isAvailable).length;
      $("slot-hint").textContent = `Còn ${openCount}/${slots.length} khung`;

      el.innerHTML = slots
        .map((s) => {
          const remain = Math.max(0, s.maxCapacity - s.bookedCount);
          const disabled = !s.isAvailable || remain <= 0;
          return `
          <button type="button" class="slot-btn ${s.id === state.selectedSlotId ? "selected" : ""}" data-slot="${s.id}" ${disabled ? "disabled" : ""}>
            <div class="slot-time">${fmtTime(s.startTime)}–${fmtTime(s.endTime)}</div>
            <div class="slot-cap">${disabled ? "Đã đầy" : `Còn ${remain}/${s.maxCapacity}`}</div>
          </button>`;
        })
        .join("");

      el.querySelectorAll("[data-slot]:not(:disabled)").forEach((btn) => {
        btn.addEventListener("click", () => {
          state.selectedSlotId = Number(btn.dataset.slot);
          el.querySelectorAll(".slot-btn").forEach((b) => b.classList.remove("selected"));
          btn.classList.add("selected");
        });
      });
    } catch (err) {
      el.innerHTML = `<div class="empty-box">Lỗi tải khung giờ: ${escapeHtml(err.message)}</div>`;
    }
  }

  // ===================== BOOKING =====================
  async function handleBooking(e) {
    e.preventDefault();
    const errBox = $("booking-error");
    errBox.hidden = true;

    const patientName = $("patient-name").value.trim();
    const patientPhone = $("patient-phone").value.trim();
    const notes = $("patient-notes").value.trim();

    if (!state.selectedDoctorId) return showErr(errBox, "Vui lòng chọn bác sĩ khám.");
    if (!state.selectedSlotId) return showErr(errBox, "Vui lòng chọn khung giờ còn trống.");
    if (!patientName || !patientPhone) return showErr(errBox, "Vui lòng nhập họ tên và số điện thoại.");

    const btn = $("btn-submit-booking");
    btn.disabled = true;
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
      renderTicket(appt);
      await joinAppointmentGroup(appt.id);
      await selectQueueDoctor(appt.doctorId);
      await loadSlots(state.selectedDoctorId);

      $("patient-notes").value = "";
      state.selectedSlotId = null;
      toast("Đã tạo lịch hẹn. Số thứ tự đang được cấp tự động.", "success");
    } catch (err) {
      showErr(errBox, err.message);
    } finally {
      btn.disabled = false;
    }
  }

  function showErr(el, msg) {
    el.textContent = msg;
    el.hidden = false;
  }

  function renderTicket(appt) {
    $("latest-appointment-card").hidden = false;
    $("ticket-appointment-id").textContent = appt.id;
    $("ticket-queue-number").textContent = appt.queueNumber ? `#${appt.queueNumber}` : "—";
    const meta = STATUS_META[appt.status] || { label: appt.status, cls: "tag-pending" };
    const badge = $("ticket-status-badge");
    badge.className = `tag ${meta.cls}`;
    badge.textContent = meta.label;

    $("ticket-details").innerHTML = `
      <div class="kv-item"><strong>Bệnh nhân</strong>${escapeHtml(appt.patientName)}</div>
      <div class="kv-item"><strong>Số điện thoại</strong>${escapeHtml(appt.patientPhone)}</div>
      <div class="kv-item"><strong>Bác sĩ</strong>${escapeHtml(appt.doctorName)}</div>
      <div class="kv-item"><strong>Phòng khám</strong>${escapeHtml(appt.roomNumber)} — ${escapeHtml(appt.specialty)}</div>
      <div class="kv-item"><strong>Khung giờ</strong>${fmtTime(appt.startTime)}–${fmtTime(appt.endTime)}</div>
      <div class="kv-item"><strong>Ghi chú</strong>${escapeHtml(appt.notes || "Không có")}</div>
    `;
    $("btn-cancel-latest").disabled = appt.status === "Cancelled" || appt.status === "Completed";
  }

  // ===================== MY APPOINTMENTS =====================
  async function loadMyAppointments() {
    const body = $("my-appointments-body");
    if (!state.user) {
      body.innerHTML = `<tr><td colspan="7" class="tbl-empty">Vui lòng đăng nhập để xem lịch hẹn của bạn.</td></tr>`;
      return;
    }
    try {
      const items = await apiFetch("/appointments/my");
      if (!items || items.length === 0) {
        body.innerHTML = `<tr><td colspan="7" class="tbl-empty">Bạn chưa có lịch hẹn nào với số điện thoại ${escapeHtml(state.user.phone)}.</td></tr>`;
        return;
      }
      body.innerHTML = items
        .map((a) => {
          const canCancel = a.status !== "Cancelled" && a.status !== "Completed";
          return `
          <tr>
            <td><span class="num-badge">${a.queueNumber || "—"}</span></td>
            <td><strong>${escapeHtml(a.doctorName)}</strong><div class="sub">Phòng ${escapeHtml(a.roomNumber)} — ${escapeHtml(a.specialty)}</div></td>
            <td>${escapeHtml(a.date)}</td>
            <td>${fmtTime(a.startTime)}–${fmtTime(a.endTime)}</td>
            <td>${statusTag(a.status)}</td>
            <td>${escapeHtml(a.notes || "—")}</td>
            <td>${canCancel ? `<button type="button" class="btn btn-danger-outline btn-xs" data-cancel="${a.id}">Hủy</button>` : "—"}</td>
          </tr>`;
        })
        .join("");

      body.querySelectorAll("[data-cancel]").forEach((btn) => {
        btn.addEventListener("click", () => openCancelModal(btn.dataset.cancel));
      });
    } catch (err) {
      body.innerHTML = `<tr><td colspan="7" class="tbl-empty">Lỗi tải dữ liệu: ${escapeHtml(err.message)}</td></tr>`;
    }
  }

  // ===================== QUEUE =====================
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
    const serving = (q.entries || []).find((e) => e.status === "Serving");
    $("kpi-serving-number").textContent = q.currentServingNumber > 0 ? `#${q.currentServingNumber}` : "—";
    $("kpi-serving-patient").textContent = serving ? serving.patientName : "Chưa gọi số";
    $("kpi-waiting-count").textContent = String(q.totalWaiting ?? 0);
    $("kpi-last-issued").textContent = String(q.lastIssuedNumber ?? 0);
    $("kpi-room-info").textContent = `Phòng ${q.roomNumber} — ${q.specialty}`;
    $("queue-updated-at").textContent = `Cập nhật: ${fmtDateTime(q.updatedAt)}`;

    const body = $("queue-table-body");
    if (!q.entries || q.entries.length === 0) {
      body.innerHTML = `<tr><td colspan="5" class="tbl-empty">Chưa có bệnh nhân nào trong hàng đợi.</td></tr>`;
      return;
    }

    body.innerHTML = q.entries
      .map(
        (e) => `
      <tr class="${e.status === "Serving" ? "row-serving" : ""}">
        <td><span class="num-badge">${e.queueNumber || "—"}</span></td>
        <td><strong>${escapeHtml(e.patientName)}</strong><div class="sub">${escapeHtml(e.patientPhone)}</div></td>
        <td>${fmtTime(e.startTime)}–${fmtTime(e.endTime)}</td>
        <td>${statusTag(e.status)}</td>
        <td>${escapeHtml(e.notes || "—")}</td>
      </tr>`
      )
      .join("");
  }

  async function runQueueAction(action, label) {
    if (!state.queueDoctorId) return;
    try {
      const q = await apiFetch(`/queues/${state.queueDoctorId}/${action}`, { method: "POST" });
      renderQueue(q);
      if (action === "next" || action === "recall") playChime();
      toast(`${label} thành công.`, "success");
    } catch (err) {
      toast(err.message, "error");
    }
  }

  // ===================== ALL APPOINTMENTS (STAFF) =====================
  async function loadAppointments(page = 1) {
    state.appointmentsPage = Math.max(1, page);
    const params = new URLSearchParams({ page: String(state.appointmentsPage), pageSize: String(CONFIG.PAGE_SIZE) });
    const search = $("filter-search").value.trim();
    const doc = $("filter-doctor").value;
    const st = $("filter-status").value;
    if (search) params.set("search", search);
    if (doc) params.set("doctorId", doc);
    if (st) params.set("status", st);

    const body = $("appointments-table-body");
    try {
      const res = await apiFetch(`/appointments?${params.toString()}`);
      state.appointmentsTotalPages = Math.max(1, res.totalPages || 1);
      $("appointments-summary").textContent = `${res.totalCount} lịch hẹn`;
      $("page-indicator").textContent = `${res.page} / ${state.appointmentsTotalPages}`;
      $("btn-prev-page").disabled = res.page <= 1;
      $("btn-next-page").disabled = res.page >= state.appointmentsTotalPages;

      if (!res.items || res.items.length === 0) {
        body.innerHTML = `<tr><td colspan="6" class="tbl-empty">Không tìm thấy lịch hẹn phù hợp.</td></tr>`;
        return;
      }

      body.innerHTML = res.items
        .map((a) => {
          const canCancel = a.status !== "Cancelled" && a.status !== "Completed";
          const canRetry = a.status === "Pending";
          return `
          <tr>
            <td><span class="num-badge">${a.queueNumber || "—"}</span></td>
            <td><strong>${escapeHtml(a.patientName)}</strong><div class="sub">${escapeHtml(a.patientPhone)}</div></td>
            <td>${escapeHtml(a.doctorName)}<div class="sub">Phòng ${escapeHtml(a.roomNumber)}</div></td>
            <td>${fmtTime(a.startTime)}–${fmtTime(a.endTime)}</td>
            <td>${statusTag(a.status)}</td>
            <td>
              <div class="btn-row">
                ${canRetry ? `<button type="button" class="btn btn-subtle btn-xs" data-retry="${a.id}">Cấp số lại</button>` : ""}
                ${canCancel ? `<button type="button" class="btn btn-danger-outline btn-xs" data-cancel="${a.id}">Hủy</button>` : "—"}
              </div>
            </td>
          </tr>`;
        })
        .join("");

      body.querySelectorAll("[data-cancel]").forEach((btn) => btn.addEventListener("click", () => openCancelModal(btn.dataset.cancel)));
      body.querySelectorAll("[data-retry]").forEach((btn) => btn.addEventListener("click", () => retryQueue(btn.dataset.retry)));
    } catch (err) {
      body.innerHTML = `<tr><td colspan="6" class="tbl-empty">Lỗi: ${escapeHtml(err.message)}</td></tr>`;
    }
  }

  async function retryQueue(id) {
    try {
      await apiFetch(`/appointments/${id}/retry-queue`, { method: "POST" });
      toast("Đã gửi lại yêu cầu cấp số.", "success");
      setTimeout(() => loadAppointments(state.appointmentsPage), 1000);
    } catch (err) {
      toast(err.message, "error");
    }
  }

  // ===================== ADMIN STATS =====================
  async function loadStats() {
    try {
      const data = await apiFetch("/stats/overview");
      $("stat-doctors").textContent = String(data.totalDoctors ?? 0);
      $("stat-total").textContent = String(data.totalAppointments ?? 0);
      $("stat-queued").textContent = String(data.queuedCount ?? 0);
      $("stat-serving").textContent = String(data.servingCount ?? 0);
      $("stat-completed").textContent = String(data.completedCount ?? 0);
      $("stat-util").textContent = `${data.overallUtilizationPercent ?? 0}%`;

      $("stats-table-body").innerHTML = (data.doctorStats || [])
        .map(
          (s) => `
        <tr>
          <td><strong>${escapeHtml(s.doctorName)}</strong></td>
          <td>${escapeHtml(s.specialty)}</td>
          <td><span class="room-tag">${escapeHtml(s.roomNumber)}</span></td>
          <td>${s.currentServingNumber > 0 ? `#${s.currentServingNumber}` : "—"}</td>
          <td>${s.queuedCount}</td>
          <td>${s.completedCount}</td>
          <td>${s.cancelledCount}</td>
          <td>
            <div class="bar-wrap">
              <div class="bar-track"><div class="bar-fill" style="width:${Math.min(100, s.utilizationPercent || 0)}%"></div></div>
              <span class="sub">${s.totalBookedSlots}/${s.totalSlotCapacity}</span>
            </div>
          </td>
        </tr>`
        )
        .join("");
    } catch (err) {
      toast(`Lỗi tải thống kê: ${err.message}`, "error");
    }
  }

  async function handleCreateDoctor(e) {
    e.preventDefault();
    const errBox = $("create-doctor-error");
    errBox.hidden = true;
    const name = $("new-doctor-name").value.trim();
    const specialty = $("new-doctor-specialty").value.trim();
    const roomNumber = $("new-doctor-room").value.trim();
    if (!name || !specialty || !roomNumber) return showErr(errBox, "Vui lòng nhập đầy đủ thông tin.");

    try {
      await apiFetch("/doctors", {
        method: "POST",
        body: JSON.stringify({ name, specialty, roomNumber, generateDefaultSlotsToday: true })
      });
      $("create-doctor-form").reset();
      toast(`Đã thêm ${name} (Phòng ${roomNumber}).`, "success");
      await loadDoctors();
      await loadStats();
    } catch (err) {
      showErr(errBox, err.message);
    }
  }

  async function handleCreateSlot(e) {
    e.preventDefault();
    const errBox = $("create-slot-error");
    errBox.hidden = true;

    const doctorId = Number($("slot-doctor-select").value);
    const date = $("slot-date").value;
    const startTime = $("slot-start").value;
    const endTime = $("slot-end").value;
    const maxCapacity = Number($("slot-capacity").value);

    if (!doctorId || !date || !startTime || !endTime || !maxCapacity) {
      return showErr(errBox, "Vui lòng nhập đầy đủ thông tin khung giờ.");
    }
    if (endTime <= startTime) {
      return showErr(errBox, "Giờ kết thúc phải sau giờ bắt đầu.");
    }

    try {
      await apiFetch(`/doctors/${doctorId}/slots`, {
        method: "POST",
        body: JSON.stringify({
          date,
          startTime: `${startTime}:00`,
          endTime: `${endTime}:00`,
          maxCapacity
        })
      });
      toast(`Đã thêm khung giờ ${startTime}–${endTime} (${maxCapacity} chỗ).`, "success");
      if (state.selectedDoctorId === doctorId) await loadSlots(doctorId);
      await loadStats();
    } catch (err) {
      showErr(errBox, err.message);
    }
  }

  async function handleExportCsv() {
    try {
      const res = await apiFetch("/appointments?page=1&pageSize=100");
      const items = res.items || [];
      if (items.length === 0) {
        toast("Chưa có dữ liệu lịch hẹn để xuất báo cáo.", "info");
        return;
      }

      const csvEscape = (v) => `"${String(v ?? "").replace(/"/g, '""')}"`;
      const header = ["Ma lich hen", "So TT", "Benh nhan", "SDT", "Bac si", "Chuyen khoa", "Phong", "Ngay", "Bat dau", "Ket thuc", "Trang thai", "Ghi chu"];
      const rows = items.map((a) => [
        a.id,
        a.queueNumber ?? "",
        a.patientName,
        a.patientPhone,
        a.doctorName,
        a.specialty,
        a.roomNumber,
        a.date,
        fmtTime(a.startTime),
        fmtTime(a.endTime),
        STATUS_META[a.status]?.label || a.status,
        a.notes ?? ""
      ]);

      const csvContent = "\uFEFF" + [header, ...rows].map((r) => r.map(csvEscape).join(",")).join("\r\n");
      const blob = new Blob([csvContent], { type: "text/csv;charset=utf-8;" });
      const url = URL.createObjectURL(blob);
      const link = document.createElement("a");
      const todayStr = new Date().toISOString().slice(0, 10);
      link.href = url;
      link.download = `bao-cao-lich-kham-${todayStr}.csv`;
      document.body.appendChild(link);
      link.click();
      link.remove();
      URL.revokeObjectURL(url);
      toast(`Đã xuất ${items.length} lịch hẹn ra file CSV.`, "success");
    } catch (err) {
      toast(`Lỗi xuất CSV: ${err.message}`, "error");
    }
  }

  // ===================== MODAL CANCEL =====================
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
      toast("Đã hủy lịch hẹn.", "success");
      if (state.latestAppointment?.id === id) {
        state.latestAppointment = updated;
        renderTicket(updated);
      }
      if (state.queueDoctorId) loadQueue(state.queueDoctorId);
      if (state.selectedDoctorId) loadSlots(state.selectedDoctorId);
      if (state.activeView === "my-appointments") loadMyAppointments();
      if (state.activeView === "appointments") loadAppointments(state.appointmentsPage);
      if (state.activeView === "admin") loadStats();
    } catch (err) {
      toast(err.message, "error");
    }
  }

  // ===================== SIGNALR =====================
  function setSignalRStatus(cls, text) {
    $("signalr-status").className = `status-pill ${cls}`;
    $("signalr-status-text").textContent = text;
  }

  function addLog(text) {
    const list = $("event-log-list");
    if (list.children.length === 1 && list.children[0].classList.contains("muted")) {
      list.innerHTML = "";
    }
    const li = document.createElement("li");
    li.textContent = `${new Date().toLocaleTimeString("vi-VN")} — ${text}`;
    list.prepend(li);
    while (list.children.length > 20) list.lastChild.remove();
  }

  async function joinDoctorGroup(docId) {
    if (state.hub?.state === signalR.HubConnectionState.Connected) {
      try { await state.hub.invoke("JoinDoctorGroup", Number(docId)); } catch {}
    }
  }
  async function leaveDoctorGroup(docId) {
    if (state.hub?.state === signalR.HubConnectionState.Connected) {
      try { await state.hub.invoke("LeaveDoctorGroup", Number(docId)); } catch {}
    }
  }
  async function joinAppointmentGroup(id) {
    state.joinedAppointmentIds.add(id);
    if (state.hub?.state === signalR.HubConnectionState.Connected) {
      try { await state.hub.invoke("JoinAppointmentGroup", id); } catch {}
    }
  }

  async function initSignalR() {
    if (typeof signalR === "undefined") {
      setSignalRStatus("pill-offline", "Ngoại tuyến");
      return;
    }

    const hub = new signalR.HubConnectionBuilder()
      .withUrl(CONFIG.SIGNALR_HUB_URL)
      .withAutomaticReconnect([0, 2000, 5000, 10000])
      .build();
    state.hub = hub;

    hub.onreconnecting(() => setSignalRStatus("pill-reconnecting", "Đang kết nối lại"));
    hub.onreconnected(async () => {
      setSignalRStatus("pill-connected", "Trực tuyến");
      if (state.queueDoctorId) await joinDoctorGroup(state.queueDoctorId);
      for (const id of state.joinedAppointmentIds) await joinAppointmentGroup(id);
    });
    hub.onclose(() => setSignalRStatus("pill-offline", "Mất kết nối"));

    hub.on("QueueNumberAssigned", (evt) => {
      const doctorId = Number(getField(evt, "doctorId"));
      const apptId = getField(evt, "appointmentId");
      const queueNo = getField(evt, "queueNumber");
      const name = getField(evt, "patientName") || "Bệnh nhân";
      addLog(`Cấp số #${queueNo} cho ${name} (phòng BS #${doctorId})`);

      if (state.latestAppointment?.id === apptId) {
        state.latestAppointment.queueNumber = queueNo;
        state.latestAppointment.status = "Queued";
        renderTicket(state.latestAppointment);
        toast(`Lịch hẹn của bạn đã được cấp số #${queueNo}.`, "success");
      }
      if (doctorId === state.queueDoctorId) loadQueue(doctorId);
      if (state.activeView === "my-appointments") loadMyAppointments();
      if (state.activeView === "appointments") loadAppointments(state.appointmentsPage);
      if (state.activeView === "admin") loadStats();
    });

    hub.on("ServingChanged", (evt) => {
      const doctorId = Number(getField(evt, "doctorId"));
      const no = Number(getField(evt, "currentServingNumber") ?? 0);
      const apptId = getField(evt, "currentAppointmentId", "appointmentId");
      const name = getField(evt, "currentPatientName");
      addLog(no > 0 ? `Mời số #${no} ${name ? `— ${name}` : ""}` : `Hoàn tất lượt khám (BS #${doctorId})`);

      if (no > 0) playChime();
      if (state.latestAppointment?.id === apptId) {
        state.latestAppointment.status = "Serving";
        renderTicket(state.latestAppointment);
      }
      if (doctorId === state.queueDoctorId) loadQueue(doctorId);
      if (state.activeView === "my-appointments") loadMyAppointments();
      if (state.activeView === "appointments") loadAppointments(state.appointmentsPage);
      if (state.activeView === "admin") loadStats();
    });

    hub.on("AppointmentCancelled", (evt) => {
      const doctorId = Number(getField(evt, "doctorId"));
      const apptId = getField(evt, "appointmentId");
      const name = getField(evt, "patientName") || "Bệnh nhân";
      addLog(`Hủy lịch của ${name}`);
      if (state.latestAppointment?.id === apptId) {
        state.latestAppointment.status = "Cancelled";
        renderTicket(state.latestAppointment);
      }
      if (doctorId === state.queueDoctorId) loadQueue(doctorId);
      if (state.selectedDoctorId === doctorId) loadSlots(doctorId);
      if (state.activeView === "my-appointments") loadMyAppointments();
      if (state.activeView === "appointments") loadAppointments(state.appointmentsPage);
      if (state.activeView === "admin") loadStats();
    });

    try {
      await hub.start();
      setSignalRStatus("pill-connected", "Trực tuyến");
      if (state.queueDoctorId) await joinDoctorGroup(state.queueDoctorId);
    } catch {
      setSignalRStatus("pill-offline", "Mất kết nối");
    }
  }

  // ===================== BOOTSTRAP =====================
  function bindEvents() {
    $("auth-tab-login").addEventListener("click", () => setAuthTab("login"));
    $("auth-tab-register").addEventListener("click", () => setAuthTab("register"));
    $("login-form").addEventListener("submit", handleLogin);
    $("register-form").addEventListener("submit", handleRegister);
    document.querySelectorAll("[data-demo-email]").forEach((btn) => {
      btn.addEventListener("click", () => {
        setAuthTab("login");
        $("login-email").value = btn.dataset.demoEmail;
        $("login-password").value = btn.dataset.demoPass;
      });
    });
    $("btn-guest-queue").addEventListener("click", async () => {
      state.guestMode = true;
      state.user = null;
      await enterApp("queue");
    });

    $("btn-auth-action").addEventListener("click", () => clearSession());
    document.querySelectorAll(".nav-item").forEach((btn) => {
      btn.addEventListener("click", () => switchView(btn.dataset.view));
    });

    $("btn-reload-doctors").addEventListener("click", loadDoctors);
    $("booking-form").addEventListener("submit", handleBooking);
    $("btn-copy-id").addEventListener("click", async () => {
      try {
        await navigator.clipboard.writeText($("ticket-appointment-id").textContent);
        toast("Đã sao chép mã lịch hẹn.", "success");
      } catch {}
    });
    $("btn-go-queue").addEventListener("click", () => switchView("queue"));
    $("btn-cancel-latest").addEventListener("click", () => {
      if (state.latestAppointment) openCancelModal(state.latestAppointment.id);
    });

    $("btn-refresh-my").addEventListener("click", loadMyAppointments);
    $("queue-doctor-select").addEventListener("change", (e) => {
      if (e.target.value) selectQueueDoctor(Number(e.target.value));
    });
    $("btn-refresh-queue").addEventListener("click", () => loadQueue(state.queueDoctorId));
    $("btn-call-next").addEventListener("click", () => runQueueAction("next", "Gọi số tiếp theo"));
    $("btn-recall").addEventListener("click", () => runQueueAction("recall", "Gọi lại"));
    $("btn-complete-serving").addEventListener("click", () => runQueueAction("complete", "Hoàn tất lượt"));
    $("btn-tv-mode").addEventListener("click", () => {
      const active = $("queue-board-container").classList.toggle("tv-mode");
      $("btn-tv-mode").textContent = active ? "Thoát chế độ TV" : "Chế độ màn hình TV";
    });
    $("btn-clear-log").addEventListener("click", () => {
      $("event-log-list").innerHTML = `<li class="muted">Chưa có cập nhật mới.</li>`;
    });

    $("filter-form").addEventListener("submit", (e) => {
      e.preventDefault();
      loadAppointments(1);
    });
    $("btn-refresh-appointments").addEventListener("click", () => loadAppointments(state.appointmentsPage));
    $("btn-prev-page").addEventListener("click", () => loadAppointments(state.appointmentsPage - 1));
    $("btn-next-page").addEventListener("click", () => loadAppointments(state.appointmentsPage + 1));

    $("btn-refresh-stats").addEventListener("click", loadStats);
    $("btn-export-csv").addEventListener("click", handleExportCsv);
    $("create-doctor-form").addEventListener("submit", handleCreateDoctor);
    $("create-slot-form").addEventListener("submit", handleCreateSlot);
    if ($("slot-date")) $("slot-date").value = new Date().toISOString().slice(0, 10);

    $("btn-sound-toggle").addEventListener("click", () => {
      state.soundEnabled = !state.soundEnabled;
      $("btn-sound-toggle").textContent = state.soundEnabled ? "Âm báo: Bật" : "Âm báo: Tắt";
    });
    document.querySelectorAll("[data-pw-toggle]").forEach((btn) => {
      btn.addEventListener("click", () => {
        const input = $(btn.dataset.pwToggle);
        if (!input) return;
        const show = input.type === "password";
        input.type = show ? "text" : "password";
        btn.textContent = show ? "Ẩn" : "Hiện";
      });
    });
    $("btn-modal-close").addEventListener("click", closeCancelModal);
    $("btn-modal-confirm").addEventListener("click", confirmCancel);
  }

  function startClock() {
    const update = () => {
      const el = $("live-clock");
      if (el) el.textContent = new Date().toLocaleTimeString("vi-VN", { hour: "2-digit", minute: "2-digit", second: "2-digit" });
    };
    update();
    setInterval(update, 1000);
  }

  document.addEventListener("DOMContentLoaded", async () => {
    $("page-date").textContent = new Date().toLocaleDateString("vi-VN", {
      weekday: "long", day: "2-digit", month: "2-digit", year: "numeric"
    });
    startClock();
    bindEvents();

    if (state.token) {
      try {
        const user = await apiFetch("/auth/me");
        state.user = user;
        await enterApp();
        return;
      } catch {
        clearSession();
      }
    }
  });
})();
