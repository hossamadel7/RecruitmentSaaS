// WhatsApp Shared Inbox — vanilla JS (no frontend framework exists in this project, so we
// stay consistent with the rest of the app: fetch() + server-rendered shell + SignalR).
(function () {
    'use strict';

    var USER = window.__INBOX_USER__ || {};
    var IS_MOBILE = window.matchMedia('(max-width: 991px)').matches;

    // The one "حالة العميل" choice on a chat (the chat status and the lead move together on the server)
    var OUTCOMES = [
        { key: 'waiting', icon: 'bi-hourglass-split', label: 'بانتظار العميل' },
        { key: 'followup', icon: 'bi-calendar-event', label: 'متابعة', needsTime: true, timeLabel: 'يوم ووقت المتابعة' },
        { key: 'booked', icon: 'bi-building-check', label: 'حجز', needsTime: true, timeLabel: 'يوم ووقت الحجز في المكتب' },
        { key: 'visited', icon: 'bi-person-check-fill', label: 'حضر للمكتب' },
        { key: 'turkey', icon: 'bi-geo-alt-fill', label: 'متواجد في الدولة' },
        { key: 'lost', icon: 'bi-x-circle', label: 'خسارة', needsReason: true }
    ];
    function outcomeOf(key) { return OUTCOMES.filter(function (o) { return o.key === key; })[0] || null; }
    // <input type="datetime-local"> value for a Date, in the viewer's local time
    function toLocalInput(d) {
        var pad = function (n) { return String(n).padStart(2, '0'); };
        return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) + 'T' + pad(d.getHours()) + ':' + pad(d.getMinutes());
    }
    function formatAppointment(value) {
        if (!value) return '';
        var d = new Date(value); // "yyyy-MM-ddTHH:mm" without a zone = local time
        return d.toLocaleDateString('ar-EG', { weekday: 'long', day: 'numeric', month: 'numeric' }) + ' — ' +
            d.toLocaleTimeString('ar-EG', { hour: 'numeric', minute: '2-digit' });
    }
    var MSG_STATUS_ICON = { 2: 'bi-clock', 3: 'bi-check', 4: 'bi-check-all', 5: 'bi-check-all', 6: 'bi-exclamation-circle-fill' };

    var state = {
        accounts: [],
        currentAccountId: null,
        currentFilter: 'all',
        countryFilter: '',
        agentFilter: '',          // '' | 'agent:<id>' | 'team:<managerId>'  (admins/managers only)
        searchTerm: '',
        searchDebounce: null,
        conversations: [],
        selectedConversationId: null,
        selectedConversation: null,
        oldestLoadedAt: null,
        hasMoreMessages: true,
        loadingMessages: false,
        hub: null,
        panelDirty: false,        // customer panel has unsaved agent/status/stage changes
        panelSavedAt: 0
    };

    // ── Helpers ──────────────────────────────────────────────────────────────
    function esc(s) {
        if (s === null || s === undefined) return '';
        return String(s)
            .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
    }

    function initials(name) {
        if (!name) return '؟';
        return name.trim().charAt(0).toUpperCase();
    }

    function timeAgo(iso) {
        if (!iso) return '';
        var d = new Date(iso);
        var diffMs = Date.now() - d.getTime();
        var mins = Math.floor(diffMs / 60000);
        if (mins < 1) return 'الآن';
        if (mins < 60) return mins + 'د';
        var hrs = Math.floor(mins / 60);
        if (hrs < 24) return hrs + 'س';
        var days = Math.floor(hrs / 24);
        if (days < 7) return days + 'ي';
        return d.toLocaleDateString('ar-EG', { day: 'numeric', month: 'short' });
    }

    // Chat list time, like WhatsApp: clock time today, "أمس", weekday this week, else the date
    function listTime(iso) {
        if (!iso) return '';
        var d = new Date(iso), now = new Date();
        var startOfToday = new Date(now.getFullYear(), now.getMonth(), now.getDate());
        var dayDiff = Math.floor((startOfToday - new Date(d.getFullYear(), d.getMonth(), d.getDate())) / 86400000);
        if (dayDiff <= 0) return d.toLocaleTimeString('ar-EG', { hour: 'numeric', minute: '2-digit' });
        if (dayDiff === 1) return 'أمس';
        if (dayDiff < 7) return d.toLocaleDateString('ar-EG', { weekday: 'long' });
        return d.toLocaleDateString('ar-EG', { day: 'numeric', month: 'numeric', year: '2-digit' });
    }

    function formatClock(iso) {
        return new Date(iso).toLocaleTimeString('ar-EG', { hour: '2-digit', minute: '2-digit' });
    }

    function formatDateSeparator(iso) {
        var d = new Date(iso);
        var today = new Date();
        var yest = new Date(); yest.setDate(today.getDate() - 1);
        if (d.toDateString() === today.toDateString()) return 'اليوم';
        if (d.toDateString() === yest.toDateString()) return 'أمس';
        return d.toLocaleDateString('ar-EG', { day: 'numeric', month: 'long', year: 'numeric' });
    }

    function csrfHeaders() { return { 'RequestVerificationToken': document.querySelector('input[name="__RequestVerificationToken"]').value }; }

    async function api(url, options) {
        options = options || {};
        options.headers = Object.assign({ 'Content-Type': 'application/json' }, csrfHeaders(), options.headers || {});
        var res = await fetch(url, options);
        if (!res.ok) {
            var body = null;
            try { body = await res.json(); } catch (e) { /* ignore */ }
            throw { status: res.status, body: body };
        }
        if (res.status === 204) return null;
        return res.json();
    }

    // ── Account tabs ─────────────────────────────────────────────────────────
    async function loadAccounts() {
        try {
            state.accounts = await api('/api/whatsapp/accounts');
        } catch (e) {
            state.accounts = [];
        }
        renderAccountTabs();
    }

    function renderAccountTabs() {
        var wrap = document.getElementById('account-tabs');
        var totalUnread = state.accounts.reduce(function (sum, a) { return sum + a.unreadCount; }, 0);

        var html = '<button class="account-tab' + (state.currentAccountId === null ? ' active' : '') + '" data-account="">' +
            'الكل' + (totalUnread > 0 ? '<span class="account-tab-badge">' + totalUnread + '</span>' : '') + '</button>';

        state.accounts.forEach(function (a) {
            html += '<button class="account-tab' + (state.currentAccountId === a.id ? ' active' : '') + '" data-account="' + a.id + '">' +
                esc(a.name) + (a.unreadCount > 0 ? '<span class="account-tab-badge">' + a.unreadCount + '</span>' : '') + '</button>';
        });

        wrap.innerHTML = html;
        wrap.querySelectorAll('.account-tab').forEach(function (btn) {
            btn.addEventListener('click', function () {
                state.currentAccountId = btn.dataset.account || null;
                renderAccountTabs();
                loadConversations();
            });
        });
    }

    // ── Conversation list ────────────────────────────────────────────────────
    function buildListQuery() {
        var params = new URLSearchParams();
        if (state.currentAccountId) params.set('accountId', state.currentAccountId);
        if (state.searchTerm) params.set('search', state.searchTerm);

        switch (state.currentFilter) {
            case 'unread': params.set('unreadOnly', 'true'); break;
            case 'blocked': params.set('blockedOnly', 'true'); break;
            case 'waiting': case 'followup': case 'booked': case 'visited': case 'turkey': case 'lost':
                params.set('outcome', state.currentFilter); break;
        }

        if (state.countryFilter) params.set('country', state.countryFilter);
        if (state.agentFilter === 'unassigned') params.set('assigned', 'unassigned');
        else if (state.agentFilter === 'ai') params.set('assigned', 'ai');
        else if (state.agentFilter.indexOf('agent:') === 0) params.set('assigned', state.agentFilter.slice(6));
        else if (state.agentFilter.indexOf('team:') === 0) params.set('team', state.agentFilter.slice(5));

        // Another filter / search / number → start again from the newest 30
        var filterKey = params.toString();
        if (filterKey !== listState.filterKey) { listState.filterKey = filterKey; listState.limit = LIST_PAGE; }
        params.set('pageSize', listState.limit);
        return params.toString();
    }

    // ── Salesperson / team filter (Admin + TeleSales Manager) ────────────────
    async function getAgents() {
        if (!agentsCache) {
            try { agentsCache = await api('/api/whatsapp/accounts/agents'); }
            catch (e) { agentsCache = []; }
        }
        return agentsCache;
    }

    async function initAgentFilter() {
        var select = document.getElementById('agent-filter');
        if (!select || (!USER.canAssign && !USER.readOnly)) return;

        var agents = await getAgents();

        // Group agents by team (their manager); agents without a manager go last
        var teams = {}, order = [], noTeam = [];
        agents.forEach(function (a) {
            if (!a.managerId || !a.managerName) { noTeam.push(a); return; }
            if (!teams[a.managerId]) { teams[a.managerId] = { name: a.managerName, agents: [] }; order.push(a.managerId); }
            teams[a.managerId].agents.push(a);
        });
        order.sort(function (x, y) { return teams[x].name.localeCompare(teams[y].name, 'ar'); });

        var html = '<option value="">كل المندوبين</option>' +
            '<option value="unassigned" id="pending-option">⏳ في انتظار التعيين</option>' +
            '<option value="ai">🤖 مساعد المبيعات (AI)</option>';
        if (USER.role === '7' && teams[USER.id]) html += '<option value="team:' + esc(USER.id) + '">👥 فريقي</option>';
        if (USER.role === '8') html += '<option value="agent:' + esc(USER.id) + '">💬 محادثاتي أنا</option>'; // the head's own chats
        order.forEach(function (mgrId) {
            var t = teams[mgrId];
            html += '<optgroup label="فريق ' + esc(t.name) + '">' +
                '<option value="team:' + esc(mgrId) + '">👥 كل فريق ' + esc(t.name) + '</option>';
            t.agents.forEach(function (a) { html += '<option value="agent:' + esc(a.id) + '">' + esc(a.fullName) + '</option>'; });
            html += '</optgroup>';
        });
        if (noTeam.length) {
            html += '<optgroup label="بدون فريق">';
            noTeam.forEach(function (a) { html += '<option value="agent:' + esc(a.id) + '">' + esc(a.fullName) + '</option>'; });
            html += '</optgroup>';
        }
        select.innerHTML = html;
        select.value = state.agentFilter || '';
        refreshPendingCount();

        select.addEventListener('change', function () {
            state.agentFilter = select.value;
            loadConversations();
        });
    }

    function setFilterChip(filter) {
        state.currentFilter = filter;
        document.querySelectorAll('#filter-row .inbox-filter-chip').forEach(function (c) {
            c.classList.toggle('active', c.dataset.filter === filter);
        });
    }

    // The chat list shows the newest 30 and loads 30 more each time you scroll to its end
    var LIST_PAGE = 30;
    var listState = { limit: LIST_PAGE, total: 0, filterKey: null, loading: false };

    async function loadConversations() {
        var listEl = document.getElementById('conversation-list');
        listState.loading = true;
        try {
            var data = await api('/api/conversations?' + buildListQuery());
            state.conversations = data.items;
            listState.total = data.totalCount;
            renderConversationList();
        } catch (e) {
            listEl.innerHTML = '<div class="inbox-empty-state"><i class="bi bi-exclamation-triangle"></i><div>تعذر تحميل المحادثات</div></div>';
        } finally {
            listState.loading = false;
        }
    }

    function loadMoreConversations() {
        if (listState.loading || state.conversations.length >= listState.total) return;
        listState.limit += LIST_PAGE;
        loadConversations();
    }

    function inboxCountry(c) { return c.routedCountry || c.adCountry; }
    function countryDisplayName(country) { return country === 'ارمينيا' ? 'أرمينا' : country; }

    function countryAssignment(c) {
        var html = countryBadge(inboxCountry(c));
        if (c.routedCountry && c.adCountry && c.routedCountry !== c.adCountry) {
            html += '<span class="country-transfer-note">تم التوزيع من ' + esc(countryDisplayName(c.adCountry)) + ' إلى ' + esc(countryDisplayName(c.routedCountry)) + '</span>';
        }
        return html;
    }

    function countryBadge(country) {
        return '<span class="conv-country-pill' + (country ? '' : ' unknown') + '" title="الدولة الحالية">' + esc(countryDisplayName(country) || 'غير محدد') + '</span>';
    }

    function renderConversationList() {
        var listEl = document.getElementById('conversation-list');

        if (!state.conversations.length) {
            listEl.innerHTML = '<div class="inbox-empty-state"><i class="bi bi-inbox"></i><div>لا توجد محادثات</div></div>';
            return;
        }

        listEl.innerHTML = state.conversations.map(function (c) {
            var agent = c.assignedSalesAgentName ? esc(c.assignedSalesAgentName) : 'غير مخصص';
            var name = (c.contactName && c.contactName.replace(/[.\s]/g, '')) ? c.contactName : c.contactPhone;
            return '' +
                '<div class="conversation-row' + (c.unreadCount > 0 ? ' unread' : '') + (c.id === state.selectedConversationId ? ' selected' : '') + '" data-id="' + c.id + '">' +
                '  <div class="conv-avatar">' + initials(name) + '</div>' +
                '  <div class="conv-body">' +
                '    <div class="conv-top-row"><span class="conv-name-group"><span class="conv-name">' + (c.isBlocked ? '<i class="bi bi-slash-circle-fill text-danger" title="محظور"></i> ' : '') + esc(name) + '</span>' + countryBadge(inboxCountry(c)) + '</span><span class="conv-time">' + listTime(c.lastMessageAt) + '</span></div>' +
                '    <div class="conv-bottom-row">' +
                '      <div class="conv-preview">' + (c.intakeStatus === 1 ? '<span class="conv-ai-badge" title="المساعد الآلي بيجمع البيانات">🤖</span>' : '') + listPreview(c) + '</div>' +
                (c.unreadCount > 0 ? '<span class="conv-unread-badge">' + c.unreadCount + '</span>' : '') +
                '    </div>' +
                '    <div class="conv-meta-row">' +
                '      <span class="conv-account-pill">' + esc(c.whatsAppAccountName) + '</span>' +
                '      <span class="conv-agent-pill"><i class="bi bi-person"></i> ' + agent + '</span>' +
                (c.leadCode ? '<span class="conv-agent-pill">' + esc(c.leadCode) + '</span>' : '') +
                '    </div>' +
                '  </div>' +
                '</div>';
        }).join('') + (state.conversations.length < listState.total
            ? '<div class="conv-list-more">جارٍ تحميل محادثات أقدم… (' + state.conversations.length + ' من ' + listState.total + ')</div>'
            : '');

        listEl.querySelectorAll('.conversation-row').forEach(function (row) {
            row.addEventListener('click', function () { selectConversation(row.dataset.id); });
        });
    }

    // WhatsApp-style last line: ticks for our own message, an icon + label for media
    var LIST_MEDIA = {
        2: ['bi-camera-fill', 'صورة'], 3: ['bi-camera-video-fill', 'فيديو'], 4: ['bi-mic-fill', 'رسالة صوتية'],
        5: ['bi-file-earmark-fill', 'ملف'], 6: ['bi-sticky-fill', 'ملصق'], 7: ['bi-geo-alt-fill', 'موقع'], 8: ['bi-person-fill', 'جهة اتصال']
    };
    function listPreview(c) {
        var out = '';
        if (c.lastMessageDirection === 2) {
            var st = c.lastMessageStatus;
            out += st === 6 ? '<i class="bi bi-exclamation-circle-fill conv-tick failed"></i>'
                 : st === 5 ? '<i class="bi bi-check2-all conv-tick read"></i>'
                 : st === 4 ? '<i class="bi bi-check2-all conv-tick"></i>'
                 : st === 3 ? '<i class="bi bi-check2 conv-tick"></i>'
                 : '<i class="bi bi-clock conv-tick"></i>';
        }
        var media = LIST_MEDIA[c.lastMessageType];
        if (media) {
            out += '<i class="bi ' + media[0] + ' conv-media-icon"></i>';
            out += '<span>' + esc(c.lastMessagePreview || media[1]) + '</span>';
        } else {
            out += '<span>' + (c.lastMessagePreview ? esc(c.lastMessagePreview) : '—') + '</span>';
        }
        return out;
    }

    // What the AI assistant has collected (and whether it's still talking)
    function intakeBox(c) {
        if (c.assignedAiSalesAgentId) return '<div class="intake-box"><strong>🤖 مساعد المبيعات</strong><p>أي رد منك يوقف تحكم المساعد. الرد التلقائي حسب إعدادات التفعيل.</p><a href="/AiSalesAdmin?conversationId=' + encodeURIComponent(c.id) + '">إدارة التحكم</a>' + (String(USER.role) === '1' ? ' · <a href="/AiSalesTraining/AdminChannel?conversationId=' + encodeURIComponent(c.id) + '">اسأل المدير</a>' : '') + '</div>';
        if (!c.intakeStatus) return '';
        var state = { 1: '🤖 المساعد الآلي بيجمع البيانات', 2: '✅ المساعد الآلي جمع البيانات', 3: '⚠️ المساعد الآلي حوّل المحادثة', 4: '👤 موظف استلم المحادثة من المساعد' }[c.intakeStatus] || '';
        function row(label, v) { return '<div class="intake-row"><span>' + label + '</span><strong>' + (v != null && v !== '' ? esc(v) : '<span class="intake-missing">لسه</span>') + '</strong></div>'; }
        return '<div class="intake-box intake-' + c.intakeStatus + '">' +
            '<div class="intake-title">' + state + '</div>' +
            row('الاسم', c.intakeName) + row('السن', c.intakeAge) + row('الوظيفة', c.intakeJob) +
            (c.intakeHandoffReason ? '<div class="intake-reason">السبب: ' + esc(c.intakeHandoffReason) + '</div>' : '') +
            (c.intakeStatus === 1 ? '<div class="intake-hint">أي رد منك أو تحويل للمحادثة هيوقف المساعد.</div>' : '') +
            '</div>';
    }

    function patchListRow(conversationId, patch) {
        var conv = state.conversations.find(function (c) { return c.id === conversationId; });
        if (!conv) { loadConversations(); return; }
        Object.assign(conv, patch);
        renderConversationList();
    }

    // ── Conversation selection / chat ───────────────────────────────────────
    async function selectConversation(id) {
        var isNewSelection = id !== state.selectedConversationId;
        if (isNewSelection && recorder) stopRecording(true); // a recording never follows you to another chat
        if (isNewSelection) state.panelDirty = false; // unsaved edits belonged to the previous chat
        state.selectedConversationId = id;
        state.oldestLoadedAt = null;
        state.hasMoreMessages = true;

        document.getElementById('chat-empty-state').style.display = 'none';
        document.getElementById('chat-active').style.display = 'flex';
        document.getElementById('chat-messages').innerHTML = '<div class="inbox-empty-state"><i class="bi bi-hourglass-split"></i></div>';

        renderConversationList();
        if (isNewSelection || currentScreen() === 'list') showScreen('chat');

        try {
            // The chat's details and its messages load at the same time (one trip to the server instead of two)
            var messagesLoaded = loadMessages(true);
            var detail = await api('/api/conversations/' + id);
            if (id !== state.selectedConversationId) return; // another chat was opened meanwhile
            state.selectedConversation = detail;
            renderChatHeader(detail);
            renderCustomerPanel(detail);
            applyWindowState(detail);
            await messagesLoaded;
            markRead(id);
            watchConversation(id);
        } catch (e) {
            if (e && e.body && e.body.heldByAi) {
                // Someone else on the team (the AI assistant) is handling this chat: say so plainly and drop it from the list.
                document.getElementById('chat-messages').innerHTML = '<div class="inbox-empty-state"><i class="bi bi-person-lock"></i><div>' + esc(e.body.error) + '</div></div>';
                state.conversations = (state.conversations || []).filter(function (c) { return c.id !== id; });
                renderConversationList();
                alert(e.body.error);
                return;
            }
            document.getElementById('chat-messages').innerHTML = '<div class="inbox-empty-state"><i class="bi bi-exclamation-triangle"></i><div>تعذر تحميل المحادثة</div></div>';
        }
    }

    // Lock the composer while WhatsApp's 24-hour window is closed; reopen it the moment the customer writes
    function applyWindowState(c) {
        var blocked = !!c.isBlocked;
        var closed = blocked || !c.canSendFreeText;
        var banner = document.getElementById('chat-window-closed');
        var blockedBanner = document.getElementById('chat-contact-blocked');
        var composer = document.getElementById('chat-composer');
        if (!banner || !composer) return;
        if (USER.readOnly) {
            banner.hidden = true;
            if (blockedBanner) blockedBanner.hidden = true;
            composer.hidden = true;
            composer.querySelectorAll('textarea, button, input').forEach(function (el) { el.disabled = true; });
            return;
        }
        banner.hidden = blocked || !closed;
        if (blockedBanner) blockedBanner.hidden = !blocked;
        composer.classList.toggle('is-locked', closed);
        composer.querySelectorAll('textarea, button, input').forEach(function (el) { el.disabled = closed; });
        if (closed && !blocked) {
            var phone = String(c.contactPhone || '').replace(/[^0-9]/g, '');
            document.getElementById('window-call-btn').href = 'tel:+' + phone;
            document.getElementById('window-call-number').textContent = '+' + phone;
        }
        clearTimeout(state.windowTimer);
        if (!closed && c.windowClosesAt) {   // lock again when the 24 hours run out while the chat is open
            var ms = new Date(c.windowClosesAt).getTime() - Date.now();
            if (ms > 0 && ms < 2147483647) state.windowTimer = setTimeout(function () { c.canSendFreeText = false; applyWindowState(c); }, ms);
        }
    }

    // ── Ready-made messages (WhatsApp templates) — only for a closed chat ──
    async function openTemplates() {
        var c = state.selectedConversation;
        if (!c) return;
        var modalEl = document.getElementById('templateModal');
        if (modalEl.parentElement !== document.body) document.body.appendChild(modalEl);
        var list = document.getElementById('template-list');
        list.innerHTML = '<div class="inbox-empty-state"><i class="bi bi-hourglass-split"></i></div>';
        bootstrap.Modal.getOrCreateInstance(modalEl).show();

        var templates;
        try { templates = await api('/api/conversations/' + c.id + '/templates'); }
        catch (e) {
            list.innerHTML = '<div class="tpl-error">' + esc((e.body && e.body.error) || 'تعذر تحميل الرسايل الجاهزة') + '</div>';
            return;
        }
        if (!templates.length) {
            list.innerHTML = '<div class="tpl-error">مفيش رسايل جاهزة متوافق عليها للرقم ده في واتساب.</div>';
            return;
        }
        list.innerHTML = templates.map(function (t, i) {
            var preview = esc(t.body).replace(/\{\{(\d+)\}\}/g, '<mark class="tpl-var">{{$1}}</mark>').replace(/\n/g, '<br>');
            var fields = '';
            for (var n = 1; n <= t.paramCount; n++) {
                var locked = t.fromBooking && t.fromBooking[n - 1];
                fields += '<label class="tpl-field"><span>{{' + n + '}}</span>' +
                    '<input type="text" class="form-control form-control-sm" maxlength="200" data-tpl="' + i + '" data-n="' + n + '" value="' + esc(t.suggested[n - 1] || '') + '"' +
                    (locked ? ' readonly title="من الحجز — لتغييره غيّر الحجز"' : '') + ' />' +
                    (locked ? '<i class="bi bi-building-check tpl-lock" title="من الحجز"></i>' : '') + '</label>';
            }
            var buttons = (t.buttons || []).map(function (b) { return '<span class="tpl-btn-chip">' + esc(b) + '</span>'; }).join('');
            return '<div class="tpl-card" data-i="' + i + '">' +
                '<div class="tpl-body">' + preview + '</div>' +
                (buttons ? '<div class="tpl-btns">' + buttons + '</div>' : '') +
                (t.needsBooking ? '<div class="tpl-needs"><i class="bi bi-building-exclamation"></i> اعمل حجز الأول (🏢 حجز) — اليوم والساعة بيتاخدوا منه</div>' : fields) +
                '<div class="tpl-error" hidden></div>' +
                '<button type="button" class="btn btn-success btn-sm w-100 tpl-send" data-i="' + i + '"' + (t.needsBooking ? ' disabled' : '') + '><i class="bi bi-send-fill"></i> إرسال</button>' +
                '</div>';
        }).join('');

        list.querySelectorAll('.tpl-send').forEach(function (btn) {
            btn.addEventListener('click', async function () {
                var i = Number(btn.dataset.i), t = templates[i];
                var card = btn.closest('.tpl-card'), err = card.querySelector('.tpl-error');
                var params = Array.prototype.map.call(card.querySelectorAll('input[data-tpl]'), function (inp) { return inp.value.trim(); });
                if (params.some(function (v) { return !v; })) { err.hidden = false; err.textContent = 'املى كل الخانات الأول'; return; }
                err.hidden = true;
                btn.disabled = true;
                btn.innerHTML = '<span class="spinner-border spinner-border-sm"></span> جارٍ الإرسال...';
                try {
                    await api('/api/conversations/' + c.id + '/template', { method: 'POST', body: JSON.stringify({ name: t.name, language: t.language, params: params }) });
                    bootstrap.Modal.getOrCreateInstance(modalEl).hide();
                    loadMessages(true);
                    loadConversations();
                } catch (e) {
                    err.hidden = false;
                    err.textContent = failureText((e.body && e.body.error) || 'واتساب رفض الرسالة');
                    btn.disabled = false;
                    btn.innerHTML = '<i class="bi bi-send-fill"></i> إرسال';
                    if (e.body && e.body.messageId) loadMessages(true);
                }
            });
        });
    }

    function renderChatHeader(c) {
        document.getElementById('chat-avatar').textContent = initials(c.contactName);
        document.getElementById('chat-header-name').textContent = (c.isBlocked ? '🚫 ' : '') + c.contactName;
        document.getElementById('chat-header-sub').textContent = c.contactPhone + (c.assignedSalesAgentName ? ' · ' + c.assignedSalesAgentName : ' · غير مخصص');
        document.getElementById('chat-header-account').textContent = c.whatsAppAccountName;
    }

    async function loadMessages(reset) {
        // "Older messages" only after the first page is in (the list starts scrolled to the top,
        // which used to fire this while the chat was still opening and leave the spinner behind)
        if (!reset && (!state.hasMoreMessages || !state.oldestLoadedAt)) return;
        if (state.loadingMessages) { if (reset) state.pendingReset = true; return; }
        state.loadingMessages = true;
        state.pendingReset = false;

        var conversationId = state.selectedConversationId;
        var url = '/api/conversations/' + conversationId + '/messages';
        if (!reset && state.oldestLoadedAt) url += '?before=' + encodeURIComponent(state.oldestLoadedAt);

        try {
            var data = await api(url);
            if (conversationId !== state.selectedConversationId) throw 'stale';   // another chat was opened meanwhile
            state.hasMoreMessages = data.hasMore;
            if (data.messages.length) state.oldestLoadedAt = data.messages[0].whatsAppTimestamp;

            var container = document.getElementById('chat-messages');
            if (reset) container.innerHTML = '';

            var html = buildMessagesHtml(data.messages);
            if (reset) {
                container.innerHTML = html || '<div class="inbox-empty-state"><i class="bi bi-chat-dots"></i><div>لا توجد رسائل بعد</div></div>';
                afterRender(container);
                container.scrollTop = container.scrollHeight;
            } else {
                var prevHeight = container.scrollHeight;
                container.insertAdjacentHTML('afterbegin', html);
                afterRender(container);
                container.scrollTop = container.scrollHeight - prevHeight;
            }
        } catch (e) { /* leave what's already rendered */ }

        state.loadingMessages = false;
        if (state.pendingReset) loadMessages(true);
    }

    // Links in a message look like WhatsApp: a preview card for the first link (site name + address),
    // then the link itself, clickable
    var LINK_RE = /(https?:\/\/[^\s<]+[^\s<.,;:!?)\]])/g;
    function linkify(text) {
        var escaped = esc(text);
        var first = escaped.match(LINK_RE);
        var card = '';
        if (first) {
            var url = first[0], host = url.replace(/^https?:\/\//, '').split(/[\/?#]/)[0];
            card = '<a class="link-card" href="' + url + '" target="_blank" rel="noopener noreferrer">' +
                '<span class="link-card-title">' + host + '</span>' +
                '<span class="link-card-url">' + url + '</span>' +
                '<span class="link-card-host">' + host + '</span></a>';
        }
        return card + escaped.replace(LINK_RE, function (u) {
            return '<a class="bubble-link" href="' + u + '" target="_blank" rel="noopener noreferrer">' + u + '</a>';
        });
    }

    function buildMessagesHtml(messages) {
        var html = '';
        var lastDate = null;
        messages.forEach(function (m) {
            var dateKey = new Date(m.whatsAppTimestamp).toDateString();
            if (dateKey !== lastDate) {
                html += '<div class="chat-date-separator">' + formatDateSeparator(m.whatsAppTimestamp) + '</div>';
                lastDate = dateKey;
            }
            html += renderBubble(m);
        });
        return html;
    }

    function mediaUrl(m) {
        if (m.localUrl) return m.localUrl; // optimistic bubble: the file is still in the browser
        return '/api/conversations/' + (m.conversationId || state.selectedConversationId) + '/messages/' + m.id + '/media';
    }

    function renderMedia(m) {
        var hasFile = m.localUrl || m.hasMedia;
        if (!hasFile) return '';
        var url = esc(mediaUrl(m));
        switch (m.messageType) {
            case 2: // image
                return '<a class="bubble-image-link" href="' + url + '" target="_blank" rel="noopener"><img class="bubble-image" src="' + url + '" loading="lazy" alt="صورة" /></a>';
            case 6: // sticker
                return '<img class="bubble-sticker" src="' + url + '" loading="lazy" alt="ملصق" />';
            case 3: // video
                return '<video class="bubble-video" src="' + url + '" controls preload="metadata" playsinline></video>';
            case 4: // voice note / audio
                return '<div class="voice-note" data-src="' + url + '">' +
                    '<button type="button" class="vn-play" aria-label="تشغيل"><i class="bi bi-play-fill"></i></button>' +
                    '<div class="vn-track"><div class="vn-progress"></div><div class="vn-knob"></div></div>' +
                    '<span class="vn-time">0:00</span>' +
                    '</div>';
            case 5: // document
                return '<a class="bubble-doc" href="' + url + '" target="_blank" rel="noopener"><i class="bi bi-file-earmark-text-fill"></i><span>' + esc(m.textBody || 'مستند') + '</span><i class="bi bi-download"></i></a>';
        }
        return '';
    }

    // Like WhatsApp: a message's direction follows its first letter (English chats read left-to-right)
    function textDir(text) {
        var m = /[A-Za-z\u00C0-\u024F]|[\u0590-\u08FF\uFB1D-\uFEFC]/.exec(text || '');
        return m && /[A-Za-z\u00C0-\u024F]/.test(m[0]) ? 'ltr' : 'rtl';
    }

    // Meta's error titles in plain Arabic for the team
    var KNOWN_FAILURES = {
        'message undeliverable': 'الرسالة ما وصلتش للعميل — ممكن يكون عمل بلوك للرقم، أو قفل/شال واتساب، أو الرقم مش عليه واتساب. كلّمه تليفون',
        're-engagement message': 'لم تُرسل: عدّت 24 ساعة من آخر رسالة من العميل (واتساب بيسمح بالرسائل العادية بس خلال 24 ساعة من آخر رسالة منه) — ابعت رسالة جاهزة',
        'business eligibility payment issue': 'لم تُرسل: مشكلة في الدفع على حساب Meta'
    };
    function failureText(error) {
        var known = error && KNOWN_FAILURES[String(error).trim().toLowerCase()];
        return known ? esc(known) : 'لم تُرسل' + (error ? ': ' + esc(error) : '');
    }

    function renderBubble(m) {
        var isOut = m.direction === 2;
        var type = m.messageType || 1;
        var statusIcon = isOut && MSG_STATUS_ICON[m.status]
            ? '<i class="bi ' + MSG_STATUS_ICON[m.status] + (m.status === 6 ? ' bubble-status-failed' : '') + (m.status === 5 ? ' bubble-status-read' : '') + ' bubble-status-icon"></i>' : '';

        var media = renderMedia(m);
        var hasMediaShown = media !== '';
        // For media the text is a caption; documents already show their name inside the file chip
        var text = (type === 1 || type === 7 || type === 8 || type === 9 || !hasMediaShown)
            ? (m.textBody || (hasMediaShown ? '' : mediaPlaceholderText(m)))
            : (type === 5 ? '' : (m.textBody || ''));
        // A customer's voice note shows its automatic transcript under the player
        var transcript = type === 4 && !isOut && hasMediaShown && !!text;

        var failure = isOut && m.status === 6
            ? '<div class="bubble-error"><i class="bi bi-exclamation-triangle-fill"></i> ' + failureText(m.errorMessage) + '</div>'
            : '';
        // Who on our side sent it — several agents/managers can write in the same chat
        var sender = isOut && m.senderUserName
            ? '<div class="bubble-sender"><i class="bi bi-person-fill"></i> ' + esc(m.senderUserName) + '</div>'
            : '';
        var meta = '<span class="bubble-meta"><span>' + formatClock(m.whatsAppTimestamp) + '</span>' + statusIcon + '</span>';

        var classes = 'chat-bubble' + (hasMediaShown ? ' has-media media-' + type : '') + (text ? ' has-text' : '');
        // Built without whitespace between tags: the bubble keeps whitespace (for line breaks in messages)
        return '<div class="chat-bubble-row ' + (isOut ? 'outgoing' : 'incoming') + '" data-message-id="' + m.id + '"' +
            (isOut && m.senderUserName ? ' data-sender="' + esc(m.senderUserName) + '"' : '') + '>' +
            '<div class="' + classes + '" dir="' + (text && !hasMediaShown ? textDir(text) : 'rtl') + '">' + sender + media +
            (text ? '<span class="bubble-text' + (transcript ? ' voice-transcript' : '') + '">' + (transcript ? '<i class="bi bi-mic-fill" title="نص الرسالة الصوتية"></i> ' : '') + linkify(text) + '</span>' : '') +
            meta + failure +
            '</div>' +
            (!USER.readOnly && m.id && m.status !== 6 && m.status !== 2 && (text || hasMediaShown)
                ? '<button type="button" class="bubble-forward-btn" data-forward="' + m.id + '" title="تحويل الرسالة لمحادثة تانية"><i class="bi bi-forward-fill"></i></button>'
                : '') +
            '</div>';
    }

    // The same message can arrive several times: the send response plus one realtime event per
    // SignalR group this user is in (org-wide, the open conversation, the assigned agent).
    function afterRender(container) {
        var prev = null;
        container.querySelectorAll('.chat-bubble-row, .chat-date-separator').forEach(function (el) {
            if (el.classList.contains('chat-bubble-row')) {
                var same = prev && prev.classList.contains('chat-bubble-row') &&
                    prev.classList.contains('outgoing') && el.classList.contains('outgoing') &&
                    prev.dataset.sender && prev.dataset.sender === el.dataset.sender;
                el.classList.toggle('same-sender', !!same);
            }
            prev = el;
        });
    }

    function lastDateSeparator(container) {
        var all = container.querySelectorAll('.chat-date-separator');
        return all.length ? all[all.length - 1] : null;
    }

    function ensureTodaySeparator(container) {
        var empty = container.querySelector('.inbox-empty-state');
        if (empty) empty.remove();
        var today = formatDateSeparator(new Date().toISOString());
        var last = lastDateSeparator(container);
        if (!last || last.textContent !== today)
            container.insertAdjacentHTML('beforeend', '<div class="chat-date-separator">' + today + '</div>');
    }

    // A photo / voice note we sent can be drawn before its upload finished (the chat reloaded meanwhile):
    // it shows only "🎤 رسالة صوتية". Redraw it once the saved message has its file.
    function refreshIfMediaArrived(row, m) {
        if (!m.hasMedia || row.querySelector('.voice-note, .bubble-image, .bubble-video, .bubble-doc, audio, video, img')) return false;
        row.outerHTML = renderBubble(m);
        return true;
    }

    function appendBubble(container, m) {
        var existing = m.id && container.querySelector('.chat-bubble-row[data-message-id="' + m.id + '"]');
        if (existing) { if (refreshIfMediaArrived(existing, m)) afterRender(container); return; }
        // Our own just-sent message: replace its pending placeholder instead of adding a second bubble
        if (m.direction === 2) {
            var key = (m.messageType || 1) + '|' + (m.textBody || '');
            var pending = Array.prototype.find.call(container.querySelectorAll('.chat-bubble-row[data-pending-key]'),
                function (row) { return row.dataset.pendingKey === key; });
            if (pending) { replacePending(pending, m); afterRender(container); return; }
        }
        container.insertAdjacentHTML('beforeend', renderBubble(m));
        afterRender(container);
        container.scrollTop = container.scrollHeight;
    }

    // Swap an optimistic bubble for the saved message; keep showing the local file meanwhile
    function replacePending(row, m) {
        var localUrl = row.dataset.localUrl;
        row.outerHTML = renderBubble(localUrl && !m.hasMedia ? Object.assign({}, m, { localUrl: localUrl }) : m);
    }

    function mediaPlaceholderText(m) {
        var labels = { 2: '📷 صورة', 3: '🎥 فيديو', 4: '🎤 رسالة صوتية', 5: '📄 مستند', 6: 'ملصق', 7: '📍 موقع', 8: '👤 جهة اتصال', 9: 'رد تفاعلي' };
        return labels[m.messageType] || 'رسالة مش ظاهرة (نوعها مش بيوصل عن طريق واتساب API)';
    }

    // A voice note's text arrived a few seconds after the voice note itself
    function showTranscript(payload) {
        if (!payload || !payload.text) return;
        var bubble = document.querySelector('.chat-bubble-row[data-message-id="' + payload.messageId + '"] .chat-bubble');
        if (!bubble || bubble.querySelector('.bubble-text')) return;
        var span = document.createElement('span');
        span.className = 'bubble-text voice-transcript';
        span.innerHTML = '<i class="bi bi-mic-fill" title="نص الرسالة الصوتية"></i> ' + linkify(payload.text);
        bubble.insertBefore(span, bubble.querySelector('.bubble-meta'));
        bubble.classList.add('has-text');
    }

    function updateBubbleStatus(payload) {
        var row = document.querySelector('.chat-bubble-row[data-message-id="' + payload.messageId + '"] .bubble-meta');
        if (!row) return;
        var icon = MSG_STATUS_ICON[payload.status];
        if (!icon) return;
        var iconEl = row.querySelector('.bubble-status-icon');
        if (!iconEl) { iconEl = document.createElement('i'); iconEl.className = 'bubble-status-icon'; row.appendChild(iconEl); }
        iconEl.className = 'bi ' + icon + (payload.status === 6 ? ' bubble-status-failed' : '') + (payload.status === 5 ? ' bubble-status-read' : '') + ' bubble-status-icon';
        // Failed after it was sent (Meta reports it a moment later): say why, right away
        var bubble = row.closest('.chat-bubble');
        if (payload.status === 6 && bubble && !bubble.querySelector('.bubble-error'))
            bubble.insertAdjacentHTML('beforeend', '<div class="bubble-error"><i class="bi bi-exclamation-triangle-fill"></i> ' + failureText(payload.errorMessage) + '</div>');
    }

    async function markRead(id) {
        if (USER.readOnly) return;
        var result = null;
        try { result = await api('/api/conversations/' + id + '/read', { method: 'POST' }); } catch (e) { /* non-fatal */ }
        // The server keeps an assigned chat unread until its own salesperson opens it.
        if (result && result.cleared === false) return;
        patchListRow(id, { unreadCount: 0 });
        loadAccounts();
    }

    // ── Composer ─────────────────────────────────────────────────────────────
    // Empties the box. Android keyboards can put the text back right after (a word still being typed
    // when send is pressed), and the agent then sends it a second time — so for a moment, a box that
    // refills with the very same text is emptied again.
    function clearComposer(input, sentText) {
        input.value = '';
        autoGrow(input);
        updateComposerButton();
        var until = Date.now() + 2500;
        var guard = function () {
            if (Date.now() > until) { input.removeEventListener('input', guard); input.removeEventListener('compositionend', guard); return; }
            if (input.value.trim() === sentText) { input.value = ''; autoGrow(input); updateComposerButton(); }
        };
        input.addEventListener('input', guard);
        input.addEventListener('compositionend', guard);
        setTimeout(guard, 300);
        setTimeout(guard, 2600);
    }

    // Optimistic send: the bubble shows immediately with a clock icon and the box clears; it is
    // swapped for the saved message when the server (or its realtime event) confirms it.
    var pendingSeq = 0;
    var lastSent = {};   // conversationId → { text, at }: the same text again within minutes is almost always by mistake
    var RESEND_WINDOW_MS = 3 * 60 * 1000;
    async function sendMessage() {
        var input = document.getElementById('composer-input');
        var text = input.value.trim();
        var conversationId = state.selectedConversationId;
        if (!text || !conversationId) return;

        var previous = lastSent[conversationId];
        if (previous && previous.text === text && Date.now() - previous.at < RESEND_WINDOW_MS
            && !confirm('الرسالة دي نفسها اتبعتت للعميل من شوية.\nتبعتها تاني؟')) {
            clearComposer(input, text);
            return;
        }
        lastSent[conversationId] = { text: text, at: Date.now() };

        clearComposer(input, text);
        input.focus();

        var container = document.getElementById('chat-messages');
        ensureTodaySeparator(container);

        var tempId = 'pending-' + (++pendingSeq);
        container.insertAdjacentHTML('beforeend', renderBubble({
            id: tempId, direction: 2, status: 2, textBody: text,
            senderUserName: USER.name, whatsAppTimestamp: new Date().toISOString()
        }));
        var tempRow = container.querySelector('.chat-bubble-row[data-message-id="' + tempId + '"]');
        tempRow.dataset.pendingKey = '1|' + text;
        afterRender(container);
        container.scrollTop = container.scrollHeight;
        updateComposerButton();
        patchListRow(conversationId, { lastMessagePreview: text, lastMessageDirection: 2, lastMessageAt: new Date().toISOString() });

        try {
            var message = await api('/api/conversations/' + conversationId + '/messages', {
                method: 'POST',
                body: JSON.stringify({ text: text })
            });
            if (!tempRow.isConnected) return; // already replaced by the realtime event, or chat switched
            if (container.querySelector('.chat-bubble-row[data-message-id="' + message.id + '"]')) tempRow.remove();
            else tempRow.outerHTML = renderBubble(message);
            afterRender(container);
        } catch (e) {
            // Not sent: sending it again is the right thing, don't warn about it
            if (lastSent[conversationId] && lastSent[conversationId].text === text) delete lastSent[conversationId];
            if (e && e.body && e.body.heldByAi) alert(e.body.error); // the AI assistant is handling this chat
            if (!tempRow.isConnected) return;
            tempRow.outerHTML = renderBubble({
                id: tempId, direction: 2, status: 6, textBody: text, senderUserName: USER.name,
                whatsAppTimestamp: new Date().toISOString(),
                errorMessage: (e.body && e.body.error) || 'تعذر الاتصال بالخادم'
            });
        }
    }

    // ── Photos, files and voice notes ───────────────────────────────────────
    // type: 2 image, 3 video, 4 audio, 5 document (same numbers as the server)
    function mediaTypeFor(mime) {
        if (/^image\//.test(mime)) return 2;
        if (/^video\//.test(mime)) return 3;
        if (/^audio\//.test(mime)) return 4;
        return 5;
    }

    async function sendMedia(blob, fileName, caption, toConversationId, recordingInfo) {
        var conversationId = toConversationId || state.selectedConversationId;
        if (!conversationId || !blob) return;
        if (conversationId !== state.selectedConversationId) {
            // Not the open chat (a voice note that finished encoding after you left): upload without drawing it here
            var bg = new FormData();
            bg.append('file', blob, fileName);
            if (caption) bg.append('caption', caption);
            if (recordingInfo) bg.append('recordingInfo', recordingInfo);
            fetch('/api/conversations/' + conversationId + '/media', { method: 'POST', body: bg, headers: csrfHeaders() }).catch(function () { });
            return;
        }

        var type = mediaTypeFor(blob.type);
        var container = document.getElementById('chat-messages');
        ensureTodaySeparator(container);

        var localUrl = URL.createObjectURL(blob);
        var tempId = 'pending-' + (++pendingSeq);
        var shownText = type === 5 ? (caption || fileName) : (caption || '');
        container.insertAdjacentHTML('beforeend', renderBubble({
            id: tempId, direction: 2, status: 2, messageType: type, textBody: shownText, localUrl: localUrl,
            senderUserName: USER.name, whatsAppTimestamp: new Date().toISOString()
        }));
        var tempRow = container.querySelector('.chat-bubble-row[data-message-id="' + tempId + '"]');
        tempRow.dataset.pendingKey = type + '|' + shownText;
        tempRow.dataset.localUrl = localUrl;
        afterRender(container);
        container.scrollTop = container.scrollHeight;
        patchListRow(conversationId, { lastMessagePreview: mediaPlaceholderText({ messageType: type }), lastMessageDirection: 2, lastMessageAt: new Date().toISOString() });

        var form = new FormData();
        form.append('file', blob, fileName);
        if (caption) form.append('caption', caption);
        if (recordingInfo) form.append('recordingInfo', recordingInfo);

        try {
            var res = await fetch('/api/conversations/' + conversationId + '/media', { method: 'POST', body: form, headers: csrfHeaders() });
            var message = await res.json().catch(function () { return null; });
            if (!res.ok) throw { body: message };
            if (!tempRow.isConnected) {
                // The chat was redrawn while uploading: fix the copy that's on screen now
                var drawn = container.isConnected && container.querySelector('.chat-bubble-row[data-message-id="' + message.id + '"]');
                if (drawn && refreshIfMediaArrived(drawn, message)) afterRender(container);
                return;
            }
            if (container.querySelector('.chat-bubble-row[data-message-id="' + message.id + '"]')) tempRow.remove();
            else replacePending(tempRow, message);
            afterRender(container);
        } catch (e) {
            if (!tempRow.isConnected) return;
            tempRow.outerHTML = renderBubble({
                id: tempId, direction: 2, status: 6, messageType: type, textBody: shownText, localUrl: localUrl,
                senderUserName: USER.name, whatsAppTimestamp: new Date().toISOString(),
                errorMessage: (e.body && e.body.error) || 'تعذر رفع الملف'
            });
        }
    }

    // Phone photos are often 4–12 MB (WhatsApp allows 5): shrink to ≤1600px JPEG like WhatsApp does
    function compressImage(file) {
        return new Promise(function (resolve) {
            if (!/^image\/(jpeg|png|heic|heif|webp)$/i.test(file.type) && file.type !== '') { resolve(file); return; }
            var img = new Image();
            var url = URL.createObjectURL(file);
            img.onload = function () {
                var max = 1600, w = img.naturalWidth, h = img.naturalHeight;
                var scale = Math.min(1, max / Math.max(w, h));
                var canvas = document.createElement('canvas');
                canvas.width = Math.round(w * scale);
                canvas.height = Math.round(h * scale);
                canvas.getContext('2d').drawImage(img, 0, 0, canvas.width, canvas.height);
                URL.revokeObjectURL(url);
                canvas.toBlob(function (b) { resolve(b || file); }, 'image/jpeg', 0.82);
            };
            img.onerror = function () { URL.revokeObjectURL(url); resolve(file); };
            img.src = url;
        });
    }

    // Photo / video picked → WhatsApp-style preview with a caption box; documents go straight out
    var previewFile = null;
    function openMediaPreview(file) {
        var type = mediaTypeFor(file.type);
        if (type === 5) { sendMedia(file, file.name, null); return; }
        previewFile = file;
        var url = URL.createObjectURL(file);
        document.getElementById('media-preview-body').innerHTML = type === 3
            ? '<video src="' + url + '" controls playsinline></video>'
            : '<img src="' + url + '" alt="" />';
        document.getElementById('media-preview-caption').value = '';
        document.getElementById('media-preview').hidden = false;
    }

    function closeMediaPreview() {
        document.getElementById('media-preview').hidden = true;
        document.getElementById('media-preview-body').innerHTML = '';
        previewFile = null;
    }

    async function sendPreviewedMedia() {
        if (!previewFile) return;
        var file = previewFile;
        var caption = document.getElementById('media-preview-caption').value.trim();
        closeMediaPreview();
        if (mediaTypeFor(file.type) === 2) {
            var jpeg = await compressImage(file);
            sendMedia(jpeg, (file.name || 'photo').replace(/\.[^.]+$/, '') + '.jpg', caption);
        } else {
            sendMedia(file, file.name || 'video.mp4', caption);
        }
    }

    // ── Voice notes ─────────────────────────────────────────────────────────
    // WhatsApp only plays OGG/Opus as a real voice note. Browsers record WebM (Chrome) or MP4
    // (Safari), so we use opus-recorder (WASM Ogg/Opus encoder) and fall back to MediaRecorder.
    var OPUS_CDN = 'https://cdn.jsdelivr.net/npm/opus-recorder@8.0.5/dist/';
    var recorder = null, recordTimer = null, recordStart = 0, opusReady = null;

    // Echo cancellation and noise suppression are for calls. On some phones the phone itself does them and
    // cuts the mic to pure silence between words, so the voice note sounds chopped. Nothing plays while
    // recording, so there is no echo to cancel (WhatsApp records the same way). Auto volume stays on.
    var VOICE_MIC = { audio: { echoCancellation: false, noiseSuppression: false, autoGainControl: true } };

    function loadScript(src) {
        return new Promise(function (resolve, reject) {
            var el = document.createElement('script');
            el.src = src; el.onload = resolve; el.onerror = reject;
            document.head.appendChild(el);
        });
    }

    function loadOpusRecorder() {
        if (!opusReady) {
            opusReady = Promise.all([
                window.Recorder ? Promise.resolve() : loadScript(OPUS_CDN + 'recorder.min.js'),
                // workers must be same-origin, so load the encoder as a blob URL
                fetch(OPUS_CDN + 'encoderWorker.min.js').then(function (r) { return r.text(); })
                    .then(function (code) { return URL.createObjectURL(new Blob([code], { type: 'application/javascript' })); })
            ]).then(function (results) { return results[1]; });
        }
        return opusReady;
    }

    function pickMediaRecorderType() {
        var types = ['audio/ogg;codecs=opus', 'audio/mp4', 'audio/aac', 'audio/mpeg'];
        if (typeof MediaRecorder === 'undefined') return null;
        for (var i = 0; i < types.length; i++) if (MediaRecorder.isTypeSupported(types[i])) return types[i];
        return null;
    }

    // One recording at a time. It belongs to the chat it started in: switching chats or going back to
    // the list throws it away, and a note still encoding when you leave goes to its own chat, never the open one.
    // Pause works like WhatsApp: listen to what you have, then carry on recording, delete or send.
    var recordElapsed = 0, recordAudio = null, recordAudioUrl = null;

    // A MediaRecorder whose recording so far can be read at any moment (to listen while paused)
    function chunkRecorder(stream, mime) {
        var mr = new MediaRecorder(stream, mime ? { mimeType: mime } : undefined);
        var chunks = [], waiting = [];
        var type = function () { return (mr.mimeType || mime || 'audio/webm').split(';')[0]; };
        var blob = function () { return new Blob(chunks, { type: type() }); };
        mr.ondataavailable = function (ev) {
            if (ev.data && ev.data.size) chunks.push(ev.data);
            var w = waiting; waiting = [];
            w.forEach(function (f) { f(); });
        };
        mr.start();
        return {
            type: type,
            pause: function () { if (mr.state === 'recording') mr.pause(); },
            resume: function () { if (mr.state === 'paused') mr.resume(); },
            snapshot: function () {
                return new Promise(function (resolve) {
                    if (mr.state === 'inactive') { resolve(blob()); return; }
                    waiting.push(function () { resolve(blob()); });
                    mr.requestData();
                });
            },
            stop: function () {
                return new Promise(function (resolve) {
                    var done = function () { stream.getTracks().forEach(function (t) { t.stop(); }); resolve(blob()); };
                    if (mr.state === 'inactive') { done(); return; }
                    mr.onstop = done;
                    mr.stop();
                });
            }
        };
    }

    // The mic is read on the audio thread (AudioWorklet), so a busy page can't drop pieces of the sound —
    // dropped pieces are what made a voice note cut out or sound sped up. Blocks of 4096 samples go
    // straight to the Ogg/Opus encoder worker; nothing is lost if the page is slow, it only arrives later.
    var CAPTURE_BLOCK = 4096, captureModuleUrl = null;
    var CAPTURE_PROCESSOR =
        'class VoiceCapture extends AudioWorkletProcessor {' +
        '  constructor() { super(); this.buf = new Float32Array(' + CAPTURE_BLOCK + '); this.n = 0; this.on = true; this.ended = false;' +
        // diagnostics: how much sound really arrived, and how often the mic sent pure silence (muted / interrupted)
        '    this.st = { quanta: 0, frames: 0, noInput: 0, silentQuanta: 0, longestSilentQuanta: 0, silentRuns: 0 }; this.run = 0;' +
        '    this.port.onmessage = (e) => {' +
        '      if (e.data === "pause") this.on = false;' +
        '      else if (e.data === "resume") this.on = true;' +
        '      else if (e.data === "stop" && !this.ended) { this.ended = true; if (this.n) this.port.postMessage(this.buf); this.port.postMessage({ stats: this.st }); this.port.postMessage("end"); }' +
        '    }; }' +
        '  process(inputs) {' +
        '    if (this.ended) return false;' +
        '    var ch = inputs[0] && inputs[0][0];' +
        '    if (!this.on) return true;' +
        '    var s = this.st; s.quanta++;' +
        '    if (!ch) { s.noInput++; return true; }' +
        '    var loud = false;' +
        '    for (var i = 0; i < ch.length; i++) {' +
        '      if (ch[i] !== 0) loud = true;' +
        '      this.buf[this.n++] = ch[i];' +
        '      if (this.n === ' + CAPTURE_BLOCK + ') { this.port.postMessage(this.buf); this.buf = new Float32Array(' + CAPTURE_BLOCK + '); this.n = 0; }' +
        '    }' +
        '    s.frames += ch.length;' +
        '    if (loud) this.run = 0;' +
        '    else { s.silentQuanta++; if (this.run === 0) s.silentRuns++; this.run++; if (this.run > s.longestSilentQuanta) s.longestSilentQuanta = this.run; }' +
        '    return true; } }' +
        'registerProcessor("voice-capture", VoiceCapture);';

    // Records `stream` to an Ogg/Opus file. Resolves once recording has really started.
    async function startOpusCapture(stream, workerUrl, onFile, diag) {
        var Ctx = window.AudioContext || window.webkitAudioContext;
        if (!Ctx || typeof AudioWorkletNode === 'undefined') throw new Error('no audio worklet');
        var ctx = new Ctx(), worker = null;
        diag.ctxRate = ctx.sampleRate;
        ctx.onstatechange = function () { diagEvent(diag, 'ctx-' + ctx.state); };
        try {
            if (!ctx.audioWorklet) throw new Error('no audio worklet');
            if (!captureModuleUrl) captureModuleUrl = URL.createObjectURL(new Blob([CAPTURE_PROCESSOR], { type: 'application/javascript' }));
            await ctx.audioWorklet.addModule(captureModuleUrl);
            if (ctx.state === 'suspended') await ctx.resume();

            worker = new Worker(workerUrl);
            var pages = [], finished = false;
            var finish = function () {
                if (finished) return;
                finished = true;
                try { worker.terminate(); } catch (e) { }
                try { ctx.close(); } catch (e) { }
                diag.pages = pages.length;
                onFile(new Blob(pages, { type: 'audio/ogg' }));
            };
            await new Promise(function (resolve, reject) {
                var timer = setTimeout(function () { reject(new Error('encoder timeout')); }, 8000);
                worker.onerror = function () { clearTimeout(timer); reject(new Error('encoder failed')); };
                worker.onmessage = function (e) {
                    var m = e.data && e.data.message;
                    if (m === 'ready') { clearTimeout(timer); resolve(); }
                    else if (m === 'page') { pages.push(e.data.page); if (e.data.samplePosition) diag.encodedSamples = e.data.samplePosition; }
                    else if (m === 'done') finish();
                };
                worker.postMessage({
                    command: 'init', originalSampleRate: ctx.sampleRate, wavSampleRate: ctx.sampleRate,
                    numberOfChannels: 1, encoderSampleRate: 48000, encoderApplication: 2049, encoderFrameSize: 20,
                    maxFramesPerPage: 40, resampleQuality: 3, bufferLength: CAPTURE_BLOCK, streamPages: true
                });
            });
            worker.postMessage({ command: 'getHeaderPages' });

            var source = ctx.createMediaStreamSource(stream);
            var node = new AudioWorkletNode(ctx, 'voice-capture', { numberOfInputs: 1, numberOfOutputs: 1, channelCount: 1, channelCountMode: 'explicit' });
            node.port.onmessage = function (e) {
                if (e.data === 'end') { diag.stopToEndMs = diag.stoppedAt ? Math.round(performance.now() - diag.stoppedAt) : null; worker.postMessage({ command: 'done' }); setTimeout(function () { if (!finished) diagEvent(diag, 'encoder-done-timeout'); finish(); }, 5000); }
                else if (e.data && e.data.stats) diag.capture = e.data.stats;
                else worker.postMessage({ command: 'encode', buffers: [e.data] });
            };
            var silent = ctx.createGain(); silent.gain.value = 0;   // keeps the graph running without playing the mic back
            source.connect(node); node.connect(silent); silent.connect(ctx.destination);
            return {
                pause: function () { node.port.postMessage('pause'); },
                resume: function () { node.port.postMessage('resume'); },
                stop: function () { node.port.postMessage('stop'); }
            };
        } catch (err) {
            if (worker) try { worker.terminate(); } catch (e) { }
            try { ctx.close(); } catch (e) { }
            throw err;
        }
    }

    function pickPreviewType() {
        if (typeof MediaRecorder === 'undefined') return null;
        var types = ['audio/webm;codecs=opus', 'audio/mp4', 'audio/ogg;codecs=opus', 'audio/webm'];
        for (var i = 0; i < types.length; i++) if (MediaRecorder.isTypeSupported(types[i])) return types[i];
        return '';
    }

    function recorderElapsed() {
        if (!recorder) return 0;
        return recordElapsed + (recorder.paused ? 0 : Date.now() - recordStart);
    }

    function showRecorderBar(on) {
        document.getElementById('chat-composer').hidden = on;
        document.getElementById('chat-recorder').hidden = !on;
        clearInterval(recordTimer);
        stopRecordPreview();
        if (on) {
            recordElapsed = 0;
            recordStart = Date.now();
            var timeEl = document.getElementById('recorder-time');
            timeEl.textContent = '0:00';
            recordTimer = setInterval(function () { timeEl.textContent = formatDuration(recorderElapsed() / 1000); }, 250);
        }
        setRecorderPaused(false);
    }

    function setRecorderPaused(paused) {
        document.getElementById('recorder-live').hidden = paused;
        document.getElementById('recorder-review').hidden = !paused;
        var btn = document.getElementById('recorder-pause');
        btn.classList.toggle('is-paused', paused);
        btn.title = paused ? 'كمّل التسجيل' : 'إيقاف مؤقت';
        btn.innerHTML = paused ? '<i class="bi bi-mic-fill"></i>' : '<i class="bi bi-pause-fill"></i>';
        document.getElementById('recorder-review-time').textContent = formatDuration(recordElapsed / 1000);
        document.getElementById('recorder-progress').style.width = '0%';
        document.getElementById('recorder-play').innerHTML = '<i class="bi bi-play-fill"></i>';
    }

    // ── Voice note diagnostics ──
    // Saved on the server with each voice note (audit log "VoiceNoteRecorded"), so a note that
    // arrives cut up can be traced to the device, mic, recorder used and what interrupted it.
    function newRecordingDiag() {
        return {
            v: 1, path: null, ua: navigator.userAgent, startedAt: new Date().toISOString(),
            t0: performance.now(), events: [], fallbackErrors: []
        };
    }

    function diagEvent(diag, name) {
        if (!diag || diag.events.length >= 120) return;
        diag.events.push([Math.round(performance.now() - diag.t0), name]);
    }

    // Mic details and events: label shows a Bluetooth headset, mute/unmute shows the phone taking the mic away
    function watchMic(diag, stream) {
        var track = stream && stream.getAudioTracks()[0];
        if (!track) return;
        var s = track.getSettings ? track.getSettings() : {};
        diag.mic = {
            label: track.label, sampleRate: s.sampleRate, channelCount: s.channelCount, sampleSize: s.sampleSize,
            latency: s.latency, echoCancellation: s.echoCancellation, noiseSuppression: s.noiseSuppression, autoGainControl: s.autoGainControl
        };
        track.addEventListener('mute', function () { diagEvent(diag, 'mic-mute'); });
        track.addEventListener('unmute', function () { diagEvent(diag, 'mic-unmute'); });
        track.addEventListener('ended', function () { diagEvent(diag, 'mic-ended'); });
    }

    function summarizeDiag(diag, blob) {
        delete diag.t0; delete diag.stoppedAt;
        diag.bytes = blob ? blob.size : 0;
        var flags = [];
        var c = diag.capture, rate = diag.ctxRate;
        if (c && rate) {
            diag.capturedMs = Math.round(c.frames / rate * 1000);
            diag.longestSilenceMs = Math.round(c.longestSilentQuanta * 128 / rate * 1000);
            if (diag.activeMs && diag.capturedMs < diag.activeMs * 0.9) flags.push('audio-missing');   // less sound than time recorded
            if (diag.longestSilenceMs >= 300) flags.push('mic-silent-gap');                            // mic sent pure zeros
            if (c.noInput) flags.push('no-input-quanta');
        }
        if (diag.encodedSamples && diag.activeMs && diag.encodedSamples / 48 < diag.activeMs * 0.9) flags.push('encoded-short');
        if (diag.mic && diag.mic.sampleRate && rate && diag.mic.sampleRate !== rate) flags.push('rate-mismatch');
        if (diag.path !== 'worklet') flags.push('fallback-' + diag.path);
        diag.events.forEach(function (ev) {
            if (/^(mic-|ctx-(suspended|interrupted)|hidden|pagehide|encoder-)/.test(ev[1]) && flags.indexOf(ev[1]) < 0) flags.push(ev[1]);
        });
        diag.flags = flags;
        return diag;
    }

    document.addEventListener('visibilitychange', function () {
        if (recorder && recorder.session.diag) diagEvent(recorder.session.diag, document.hidden ? 'hidden' : 'visible');
    });
    window.addEventListener('pagehide', function () {
        if (recorder && recorder.session.diag) diagEvent(recorder.session.diag, 'pagehide');
    });

    function finishRecording(blob, ext, conversationId, session) {
        if (recorder && recorder.session === session) { showRecorderBar(false); recorder = null; }
        if (session.cancelled || !blob || blob.size < 1200) return; // deleted, or a mis-tap
        var info = null;
        try { info = session.diag ? JSON.stringify(summarizeDiag(session.diag, blob)) : null; } catch (e) { info = null; }
        sendMedia(blob, 'voice-' + Date.now() + '.' + ext, null, conversationId, info);
    }

    async function startRecording() {
        if (recorder || !state.selectedConversationId) return;
        var conversationId = state.selectedConversationId;
        var session = { cancelled: false, diag: newRecordingDiag() };
        var diag = session.diag;
        var previewMime = pickPreviewType();
        diag.previewMime = previewMime;
        var micStream = null;
        try {
            var captureWorkerUrl = await loadOpusRecorder();
            micStream = await navigator.mediaDevices.getUserMedia(VOICE_MIC);
            watchMic(diag, micStream);
            var capturePreview = null;
            var capture = await startOpusCapture(micStream, captureWorkerUrl, function (blob) {
                var done = function () { finishRecording(blob, 'ogg', conversationId, session); };
                if (capturePreview) capturePreview.stop().then(done, done);
                else { micStream.getTracks().forEach(function (t) { t.stop(); }); done(); }
            }, diag);
            diag.path = 'worklet';
            // the same microphone stream, recorded plainly, only for listening while paused
            if (previewMime !== null) {
                try { capturePreview = chunkRecorder(micStream, previewMime); diag.preview = true; }
                catch (e) { capturePreview = null; diag.preview = false; }
            }
            recorder = {
                session: session, conversationId: conversationId, paused: false,
                pause: function () { capture.pause(); if (capturePreview) capturePreview.pause(); },
                resume: function () { capture.resume(); if (capturePreview) capturePreview.resume(); },
                listen: function () { return capturePreview ? capturePreview.snapshot() : Promise.resolve(null); },
                stop: function () { capture.stop(); }
            };
            if (conversationId !== state.selectedConversationId) { session.cancelled = true; recorder.stop(); recorder = null; return; } // left while the mic was opening
            showRecorderBar(true);
            return;
        } catch (e) {
            // no microphone permission: nothing else will work either
            if (e && (e.name === 'NotAllowedError' || e.name === 'NotFoundError' || e.name === 'SecurityError')) {
                alert('لازم تسمح للموقع باستخدام الميكروفون عشان تسجل رسالة صوتية');
                return;
            }
            if (micStream) micStream.getTracks().forEach(function (t) { t.stop(); });
            diag.fallbackErrors.push('worklet: ' + ((e && (e.name + ' ' + e.message)) || e));
            /* older browser: fall back to the previous recorders below */
        }
        try {
            var workerUrl = await loadOpusRecorder();
            if (!window.Recorder || !window.Recorder.isRecordingSupported()) throw new Error('opus unsupported');
            var rec = new window.Recorder({ encoderPath: workerUrl, mediaTrackConstraints: VOICE_MIC.audio, numberOfChannels: 1, encoderSampleRate: 48000, streamPages: false, maxFramesPerPage: 40 });
            var preview = null;
            rec.ondataavailable = function (bytes) {
                if (preview) preview.stop();
                if (rec.encodedSamplePosition) diag.encodedSamples = rec.encodedSamplePosition;
                finishRecording(new Blob([bytes], { type: 'audio/ogg' }), 'ogg', conversationId, session);
            };
            await rec.start();
            diag.path = 'opus-recorder';
            if (rec.audioContext) diag.ctxRate = rec.audioContext.sampleRate;
            if (rec.stream) watchMic(diag, rec.stream);
            if (conversationId !== state.selectedConversationId) { session.cancelled = true; rec.stop(); return; } // left while the mic was opening
            // WhatsApp needs the Ogg/Opus file above; a second, plain recording is only for listening while paused
            if (previewMime !== null) {
                try { preview = chunkRecorder(await navigator.mediaDevices.getUserMedia(VOICE_MIC), previewMime); diag.preview = 'second-mic'; }
                catch (e) { preview = null; diag.preview = false; }
            }
            recorder = {
                session: session, conversationId: conversationId, paused: false,
                pause: function () { rec.pause(); if (preview) preview.pause(); },
                resume: function () { rec.resume(); if (preview) preview.resume(); },
                listen: function () { return preview ? preview.snapshot() : Promise.resolve(null); },
                stop: function () { rec.stop(); }
            };
            showRecorderBar(true);
            return;
        } catch (e) { diag.fallbackErrors.push('opus-recorder: ' + ((e && (e.name + ' ' + e.message)) || e)); /* fall back to the browser recorder below */ }

        var mime = pickMediaRecorderType();
        if (!mime) { alert('المتصفح ده مش بيدعم تسجيل رسائل صوتية لواتساب'); return; }
        try {
            var stream = await navigator.mediaDevices.getUserMedia(VOICE_MIC);
            watchMic(diag, stream);
            var cr = chunkRecorder(stream, mime);
            diag.path = 'media-recorder';
            diag.mime = mime;
            if (conversationId !== state.selectedConversationId) { cr.stop(); return; }
            var baseType = mime.split(';')[0];
            var ext = baseType === 'audio/ogg' ? 'ogg' : baseType === 'audio/mpeg' ? 'mp3' : 'm4a';
            recorder = {
                session: session, conversationId: conversationId, paused: false,
                pause: cr.pause, resume: cr.resume,
                listen: cr.snapshot,
                stop: function () { cr.stop().then(function (blob) { finishRecording(blob, ext, conversationId, session); }); }
            };
            showRecorderBar(true);
        } catch (err) {
            alert('لازم تسمح للموقع باستخدام الميكروفون عشان تسجل رسالة صوتية');
        }
    }

    function stopRecording(cancel) {
        if (!recorder) return;
        recorder.session.cancelled = !!cancel;
        var diag = recorder.session.diag;
        if (diag) { diag.activeMs = Math.round(recorderElapsed()); diag.stoppedAt = performance.now(); diagEvent(diag, 'stop'); }
        stopRecordPreview();
        recorder.stop();
        if (cancel) { showRecorderBar(false); recorder = null; }
    }

    function togglePauseRecording() {
        if (!recorder) return;
        if (recorder.paused) {
            stopRecordPreview();
            recorder.resume();
            recorder.paused = false;
            diagEvent(recorder.session.diag, 'resume');
            recordStart = Date.now();
            setRecorderPaused(false);
        } else {
            recordElapsed += Date.now() - recordStart;
            recorder.pause();
            recorder.paused = true;
            diagEvent(recorder.session.diag, 'pause');
            setRecorderPaused(true);
        }
    }

    // Listen to the recording so far (only while paused)
    async function toggleRecordPreview() {
        if (!recorder || !recorder.paused) return;
        var playBtn = document.getElementById('recorder-play');
        if (recordAudio) {
            if (recordAudio.paused) recordAudio.play(); else recordAudio.pause();
            return;
        }
        var blob = await recorder.listen();
        if (!blob || !blob.size) { alert('المتصفح ده مش بيقدر يشغل التسجيل قبل الإرسال'); return; }
        if (!recorder || !recorder.paused) return;
        recordAudioUrl = URL.createObjectURL(blob);
        recordAudio = new Audio(recordAudioUrl);
        var total = recordElapsed / 1000;
        var progress = document.getElementById('recorder-progress'), timeEl = document.getElementById('recorder-review-time');
        recordAudio.addEventListener('play', function () { playBtn.innerHTML = '<i class="bi bi-pause-fill"></i>'; });
        recordAudio.addEventListener('pause', function () { playBtn.innerHTML = '<i class="bi bi-play-fill"></i>'; });
        recordAudio.addEventListener('timeupdate', function () {
            if (!recordAudio) return;
            progress.style.width = Math.min(100, total ? (recordAudio.currentTime / total) * 100 : 0) + '%';
            timeEl.textContent = formatDuration(recordAudio.currentTime);
        });
        recordAudio.addEventListener('ended', function () { progress.style.width = '0%'; timeEl.textContent = formatDuration(total); });
        recordAudio.play().catch(function () { /* nothing to play yet */ });
    }

    function stopRecordPreview() {
        if (recordAudio) { recordAudio.pause(); recordAudio = null; }
        if (recordAudioUrl) { URL.revokeObjectURL(recordAudioUrl); recordAudioUrl = null; }
    }

    function formatDuration(sec) {
        sec = Math.max(0, Math.floor(sec || 0));
        return Math.floor(sec / 60) + ':' + String(sec % 60).padStart(2, '0');
    }

    // Mic when the box is empty, send arrow when there's text — like WhatsApp
    function updateComposerButton() {
        var input = document.getElementById('composer-input');
        var btn = document.getElementById('composer-send-btn');
        var hasText = input.value.trim().length > 0;
        btn.classList.toggle('is-mic', !hasText);
        btn.innerHTML = hasText ? '<i class="bi bi-send-fill"></i>' : '<i class="bi bi-mic-fill"></i>';
        btn.title = hasText ? 'إرسال' : 'تسجيل رسالة صوتية';
    }

    // ── Voice-note player (one at a time, like WhatsApp) ────────────────────
    var activeAudio = null, activeNote = null;
    function toggleVoiceNote(note) {
        if (activeNote === note && activeAudio) {
            if (activeAudio.paused) activeAudio.play(); else activeAudio.pause();
            return;
        }
        if (activeAudio) { activeAudio.pause(); setNoteIcon(activeNote, false); }
        activeNote = note;
        activeAudio = new Audio(note.dataset.src);
        var progress = note.querySelector('.vn-progress'), knob = note.querySelector('.vn-knob'), time = note.querySelector('.vn-time');
        activeAudio.addEventListener('play', function () { setNoteIcon(note, true); });
        activeAudio.addEventListener('pause', function () { setNoteIcon(note, false); });
        activeAudio.addEventListener('loadedmetadata', function () { if (isFinite(activeAudio.duration)) time.textContent = formatDuration(activeAudio.duration); });
        activeAudio.addEventListener('timeupdate', function () {
            var d = activeAudio.duration;
            var pct = d && isFinite(d) ? (activeAudio.currentTime / d) * 100 : 0;
            progress.style.width = pct + '%';
            knob.style.insetInlineStart = pct + '%';
            time.textContent = formatDuration(activeAudio.currentTime);
        });
        activeAudio.addEventListener('ended', function () { setNoteIcon(note, false); progress.style.width = '0%'; knob.style.insetInlineStart = '0%'; });
        activeAudio.addEventListener('error', function () { time.textContent = 'تعذر التشغيل'; setNoteIcon(note, false); });
        activeAudio.play().catch(function () { /* autoplay blocked or failed — the error handler shows it */ });
    }

    function setNoteIcon(note, playing) {
        if (!note) return;
        note.querySelector('.vn-play').innerHTML = playing ? '<i class="bi bi-pause-fill"></i>' : '<i class="bi bi-play-fill"></i>';
    }

    function seekVoiceNote(note, clientX) {
        if (activeNote !== note || !activeAudio || !isFinite(activeAudio.duration)) return;
        var track = note.querySelector('.vn-track').getBoundingClientRect();
        var ratio = (clientX - track.left) / track.width;
        if (document.dir === 'rtl' || document.documentElement.dir === 'rtl') ratio = 1 - ratio;
        activeAudio.currentTime = Math.min(Math.max(ratio, 0), 1) * activeAudio.duration;
    }

    function autoGrow(el) {
        el.style.height = 'auto';
        el.style.height = Math.min(el.scrollHeight, 120) + 'px';
        // Only show a scrollbar once the text is taller than the max height
        el.style.overflowY = el.scrollHeight > 120 ? 'auto' : 'hidden';
    }

    // ── Customer / Lead panel ────────────────────────────────────────────────
    function renderCustomerPanel(c) {
        var body = document.getElementById('customer-panel-body');

        var agentField = USER.canAssign
            ? '<select id="cp-agent-select" class="form-select form-select-sm mt-1"><option value="">— غير مخصص —</option></select>'
            : '<div class="customer-field-value">' + (c.assignedSalesAgentName ? esc(c.assignedSalesAgentName) : 'غير مخصص') + '</div>';

        body.innerHTML = '' +
            '<div class="customer-avatar-lg">' + initials(c.contactName) + '</div>' +
            '<div style="text-align:center;font-weight:700;font-size:15px">' + esc(c.contactName) + '</div>' +
            '<div style="text-align:center;color:var(--text-muted);font-size:12px;margin-bottom:6px">' + esc(c.contactPhone) + '</div>' +

            intakeBox(c) +
            '<div class="customer-field"><span class="customer-field-label">السن</span><span class="customer-field-value">' + (c.age != null ? esc(c.age) + ' سنة' : 'غير معروف') + '</span></div>' +
            (c.job ? '<div class="customer-field"><span class="customer-field-label">الوظيفة</span><span class="customer-field-value">' + esc(c.job) + '</span></div>' : '') +
            '<div class="customer-field"><span class="customer-field-label">دولة الإعلان</span><span class="customer-field-value">' + countryAssignment(c) + '</span></div>' +
            '<div class="customer-field"><span class="customer-field-label">رقم الواتساب المستقبِل</span><span class="customer-field-value">' + esc(c.whatsAppAccountName) + '</span></div>' +
            '<div class="customer-field"><span class="customer-field-label">أول رقم تواصل معه العميل</span><span class="customer-field-value">' +
                (c.firstContactPhoneNumber ? esc(c.firstContactAccountName || '') + ' (<bdi dir="ltr">' + esc(c.firstContactPhoneNumber) + '</bdi>)' : 'لم يتواصل بعد') + '</span></div>' +
            (c.referralSourceId ? '<div class="customer-field"><span class="customer-field-label">مصدر المحادثة</span><span class="customer-field-value">' +
                esc((c.adCountry ? 'إعلان ' + countryDisplayName(c.adCountry) + ' — ' : '') + (c.referralCampaignName || c.referralHeadline || 'إعلان Meta')) +
                '<small style="display:block;color:var(--text-muted);margin-top:3px">Ad ID: ' + esc(c.referralSourceId) + '</small></span></div>' : '') +
            '<div class="customer-field"><span class="customer-field-label">المندوب المسؤول</span>' + agentField + '</div>' +
            '<div class="customer-field"><span class="customer-field-label">حالة العميل</span>' +
            '  <div class="outcome-options" id="cp-outcome" role="radiogroup">' +
            OUTCOMES.map(function (o) {
                return '<button type="button" class="outcome-chip outcome-' + o.key + '" data-outcome="' + o.key + '" role="radio">' +
                    '<i class="bi ' + o.icon + '"></i> ' + o.label + '</button>';
            }).join('') +
            '  </div>' +
            '  <div class="outcome-extra" id="cp-outcome-time-box" hidden>' +
            '    <label class="outcome-extra-label" for="cp-outcome-at" id="cp-outcome-at-label"></label>' +
            '    <input type="datetime-local" id="cp-outcome-at" class="form-control form-control-sm" />' +
            '    <div class="outcome-quick">' +
            '      <button type="button" class="btn btn-sm btn-ghost" data-outcome-day="0">النهارده</button>' +
            '      <button type="button" class="btn btn-sm btn-ghost" data-outcome-day="1">بكره</button>' +
            '      <button type="button" class="btn btn-sm btn-ghost" data-outcome-day="2">بعد بكره</button>' +
            '    </div>' +
            '  </div>' +
            '  <input type="text" id="cp-outcome-reason" class="form-control form-control-sm mt-2" maxlength="500" placeholder="سبب الخسارة (مطلوب)" hidden />' +
            '  <div class="outcome-current" id="cp-outcome-current"></div>' +
            '</div>' +
            (c.leadCode ? '<div class="customer-field"><span class="customer-field-label">كود العميل المحتمل</span><span class="customer-field-value">' + esc(c.leadCode) + (c.leadFullName ? ' — ' + esc(c.leadFullName) : '') + '</span></div>' : '') +

            (USER.canAssign ? '<div class="customer-field"><span class="customer-field-label">حظر العميل</span>' +
            '<button type="button" id="cp-block-btn" class="btn btn-sm w-100 ' + (c.isBlocked ? 'btn-outline-success' : 'btn-outline-danger') + '">' +
            '<i class="bi ' + (c.isBlocked ? 'bi-unlock-fill' : 'bi-slash-circle-fill') + '"></i> ' + (c.isBlocked ? 'فك الحظر' : 'حظر العميل') + '</button></div>' : '') +

            '<div class="panel-section-title">ملاحظات داخلية</div>' +
            '<div id="cp-notes-list"><div class="skeleton-line" style="width:80%"></div></div>' +
            '<textarea id="cp-note-input" class="form-control form-control-sm mt-2" rows="2" placeholder="أضف ملاحظة داخلية (لن تُرسل للعميل)"></textarea>' +
            '<button id="cp-note-add-btn" class="btn btn-sm btn-primary mt-2 w-100">إضافة ملاحظة</button>' +


            // Sticky at the bottom of the panel so it's reachable without scrolling back up
            '<div class="cp-save-bar">' +
            '  <div id="cp-save-msg" class="cp-save-msg"></div>' +
            '  <button id="cp-save-btn" class="btn btn-primary w-100" disabled><i class="bi bi-check-lg"></i> حفظ التغييرات</button>' +
            '</div>';

        // Agent / status / stage are edited together and saved with one button
        var initialAt = c.outcome === 'booked' ? (c.appointmentAt || '')
            : c.outcome === 'followup' && c.nextFollowUpAt ? toLocalInput(new Date(c.nextFollowUpAt)) : '';
        var saved = {
            agentId: c.assignedSalesAgentId || '',
            outcome: c.outcome || '',
            at: initialAt,
            reason: c.outcome === 'lost' ? (c.lostReason || '').trim() : ''
        };
        var picked = saved.outcome;
        var saveBtn = document.getElementById('cp-save-btn');
        var saveMsg = document.getElementById('cp-save-msg');
        var UNSAVED = 'لديك تغييرات غير محفوظة';

        function current() {
            var agentSelect = document.getElementById('cp-agent-select');
            return {
                agentId: agentSelect ? agentSelect.value : saved.agentId,
                outcome: picked,
                at: document.getElementById('cp-outcome-at').value,
                reason: document.getElementById('cp-outcome-reason').value.trim()
            };
        }
        function showOutcome() {
            var o = outcomeOf(picked);
            body.querySelectorAll('.outcome-chip').forEach(function (b) {
                var on = b.dataset.outcome === picked;
                b.classList.toggle('active', on);
                b.setAttribute('aria-checked', on ? 'true' : 'false');
            });
            document.getElementById('cp-outcome-time-box').hidden = !(o && o.needsTime);
            if (o && o.needsTime) document.getElementById('cp-outcome-at-label').textContent = o.timeLabel;
            document.getElementById('cp-outcome-reason').hidden = !(o && o.needsReason);
            var info = '';
            if (saved.outcome === 'booked' && saved.at) info = '<i class="bi bi-building-check"></i> الحجز: ' + esc(formatAppointment(saved.at));
            else if (saved.outcome === 'followup' && saved.at) info = '<i class="bi bi-calendar-event"></i> المتابعة: ' + esc(formatAppointment(saved.at));
            else if (saved.outcome === 'lost' && saved.reason) info = '<i class="bi bi-x-circle"></i> السبب: ' + esc(saved.reason);
            document.getElementById('cp-outcome-current').innerHTML = info;
        }
        function refreshDirty() {
            var now = current();
            var o = outcomeOf(now.outcome);
            var dirty = now.agentId !== saved.agentId || now.outcome !== saved.outcome ||
                (o && o.needsTime && now.at !== saved.at) || (o && o.needsReason && now.reason !== saved.reason);
            saveBtn.disabled = !dirty;
            state.panelDirty = dirty;
            if (dirty) { saveMsg.className = 'cp-save-msg'; saveMsg.textContent = UNSAVED; }
            else if (saveMsg.textContent === UNSAVED) saveMsg.textContent = '';
        }

        if (USER.canAssign) populateAgentSelect(c.assignedSalesAgentId).then(refreshDirty);
        var blockBtn = document.getElementById('cp-block-btn');
        if (blockBtn) blockBtn.addEventListener('click', async function () {
            var next = !c.isBlocked;
            if (next && !confirm('حظر العميل؟ مش هيظهر في الشغل اليومي ومش هيتبعتله أو يترد عليه من النظام.')) return;
            blockBtn.disabled = true;
            try {
                await api('/api/conversations/' + c.id + '/block', { method: 'POST', body: JSON.stringify({ blocked: next }) });
                c.isBlocked = next;
                renderChatHeader(c);
                applyWindowState(c);
                renderCustomerPanel(c);
                loadAccounts();
                loadConversations();
            } catch (e) {
                blockBtn.disabled = false;
                alert((e.body && e.body.error) || 'تعذر تغيير الحظر');
            }
        });
        body.addEventListener('change', function (e) {
            if (['cp-agent-select', 'cp-outcome-at'].indexOf(e.target.id) !== -1) refreshDirty();
        });
        document.getElementById('cp-outcome-at').value = saved.at;
        document.getElementById('cp-outcome-reason').value = saved.reason;
        document.getElementById('cp-outcome-at').addEventListener('input', refreshDirty);
        document.getElementById('cp-outcome-reason').addEventListener('input', refreshDirty);
        body.querySelectorAll('.outcome-chip').forEach(function (b) {
            b.addEventListener('click', function () {
                picked = b.dataset.outcome;
                var o = outcomeOf(picked);
                var atInput = document.getElementById('cp-outcome-at');
                // Switching between متابعة and حجز: the time picked for the other one doesn't carry over
                atInput.value = picked === saved.outcome ? saved.at : '';
                if (o && o.needsTime) atInput.min = toLocalInput(new Date());
                showOutcome();
                refreshDirty();
                if (o && o.needsTime && !atInput.value) atInput.focus();
                if (o && o.needsReason) document.getElementById('cp-outcome-reason').focus();
            });
        });
        // Quick days keep the time of day already picked (11:00 when none)
        body.querySelectorAll('[data-outcome-day]').forEach(function (b) {
            b.addEventListener('click', function () {
                var atInput = document.getElementById('cp-outcome-at');
                var d = new Date();
                d.setDate(d.getDate() + Number(b.dataset.outcomeDay));
                var time = atInput.value ? atInput.value.slice(11, 16) : '11:00';
                atInput.value = toLocalInput(d).slice(0, 10) + 'T' + time;
                refreshDirty();
            });
        });
        showOutcome();

        saveBtn.addEventListener('click', async function () {
            var now = current();
            var picked0 = outcomeOf(now.outcome);
            var problem = picked0 && picked0.needsTime && !now.at ? 'حدد ' + picked0.timeLabel + ' قبل الحفظ'
                : picked0 && picked0.needsReason && !now.reason ? 'اكتب سبب الخسارة قبل الحفظ' : '';
            if (problem) {
                saveMsg.className = 'cp-save-msg error';
                saveMsg.textContent = problem;
                return;
            }
            saveBtn.disabled = true;
            saveBtn.innerHTML = '<span class="spinner-border spinner-border-sm"></span> جارٍ الحفظ...';
            saveMsg.textContent = '';
            try {
                if (now.agentId !== saved.agentId) {
                    await api('/api/conversations/' + c.id + '/assign', { method: 'POST', body: JSON.stringify({ agentId: now.agentId || null }) });
                    saved.agentId = now.agentId;
                    var agentSelect = document.getElementById('cp-agent-select');
                    var agentName = now.agentId ? agentSelect.options[agentSelect.selectedIndex].text : null;
                    document.getElementById('chat-header-sub').textContent = c.contactPhone + ' · ' + (agentName || 'غير مخصص');
                }
                var o = outcomeOf(now.outcome);
                if (o && (now.outcome !== saved.outcome || (o.needsTime && now.at !== saved.at) || (o.needsReason && now.reason !== saved.reason))) {
                    // متابعة is a moment (sent as UTC); a حجز is an office time, sent as typed (Egypt time)
                    var at = !o.needsTime ? null : now.outcome === 'followup' ? new Date(now.at).toISOString() : now.at;
                    await api('/api/conversations/' + c.id + '/outcome', {
                        method: 'POST',
                        body: JSON.stringify({ outcome: now.outcome, at: at, reason: o.needsReason ? now.reason : null })
                    });
                    saved.outcome = now.outcome;
                    saved.at = o.needsTime ? now.at : '';
                    saved.reason = o.needsReason ? now.reason : '';
                    showOutcome();
                }
                state.panelSavedAt = Date.now();
                saveMsg.className = 'cp-save-msg success';
                saveMsg.innerHTML = '<i class="bi bi-check-circle-fill"></i> تم الحفظ';
                loadConversations();
            } catch (e) {
                saveMsg.className = 'cp-save-msg error';
                saveMsg.textContent = 'تعذر الحفظ' + (e.body && e.body.error ? ': ' + e.body.error : '');
            } finally {
                saveBtn.innerHTML = '<i class="bi bi-check-lg"></i> حفظ التغييرات';
                refreshDirty(); // leaves the success/error message in place
            }
        });
        document.getElementById('cp-note-add-btn').addEventListener('click', function () { addNote(c.id); });

        loadNotes(c.id);
        if (USER.readOnly) {
            body.querySelectorAll('input, select, textarea, button').forEach(function (el) { el.disabled = true; });
            body.querySelector('.cp-save-bar').hidden = true;
            document.getElementById('cp-note-input').hidden = true;
            document.getElementById('cp-note-add-btn').hidden = true;
            body.querySelector('.outcome-quick').hidden = true;
        }
    }

    var agentsCache = null;
    async function populateAgentSelect(currentAgentId) {
        var select = document.getElementById('cp-agent-select');
        if (!select) return;

        await getAgents();

        agentsCache.forEach(function (agent) {
            var opt = document.createElement('option');
            opt.value = agent.id;
            opt.textContent = agent.fullName;
            if (agent.id === currentAgentId) opt.selected = true;
            select.appendChild(opt);
        });
    }




    async function loadNotes(id) {
        var list = document.getElementById('cp-notes-list');
        try {
            var notes = await api('/api/conversations/' + id + '/notes');
            list.innerHTML = notes.length
                ? notes.map(function (n) {
                    return '<div class="note-item">' + esc(n.body) + '<div class="note-meta">' + esc(n.authorName) + ' · ' + timeAgo(n.createdAt) + '</div></div>';
                }).join('')
                : '<div style="font-size:11.5px;color:var(--text-muted)">لا توجد ملاحظات</div>';
        } catch (e) { list.innerHTML = ''; }
    }

    async function addNote(id) {
        var input = document.getElementById('cp-note-input');
        var body = input.value.trim();
        if (!body) return;
        try {
            await api('/api/conversations/' + id + '/notes', { method: 'POST', body: JSON.stringify({ body: body }) });
            input.value = '';
            loadNotes(id);
        } catch (e) { alert('تعذر إضافة الملاحظة'); }
    }

    // ── Mobile screen navigation ─────────────────────────────────────────────
    var SCREENS = ['list', 'chat', 'customer'];
    var ignoreNextPop = false;

    function currentScreen() {
        var columns = document.getElementById('inbox-columns');
        return columns.classList.contains('screen-customer') ? 'customer'
             : columns.classList.contains('screen-chat') ? 'chat' : 'list';
    }

    function showScreen(name, fromHistory) {
        if (name === 'list' && recorder) stopRecording(true); // back to the chat list throws the recording away
        var columns = document.getElementById('inbox-columns');
        columns.classList.remove('screen-chat', 'screen-customer');
        if (name === 'chat') columns.classList.add('screen-chat');
        if (name === 'customer') columns.classList.add('screen-customer');
        document.body.classList.toggle('inbox-fullscreen', IS_MOBILE && name !== 'list');

        // Mirror the screen stack in browser history so the phone's back button goes back a screen
        if (!IS_MOBILE || fromHistory) return;
        var depth = SCREENS.indexOf(name);
        var current = (history.state && history.state.inboxDepth) || 0;
        if (depth > current) {
            history.pushState({ inboxDepth: depth }, '');
        } else if (depth < current) {
            ignoreNextPop = true; // the screen is already shown; just rewind history to match
            history.go(depth - current);
        }
    }

    window.addEventListener('popstate', function (e) {
        if (ignoreNextPop) { ignoreNextPop = false; return; }
        var depth = (e.state && e.state.inboxDepth) || 0;
        showScreen(SCREENS[depth] || 'list', true);
    });

    // Several realtime events arrive per message (new message, unread count, assignment…) and
    // each used to reload the chat list + account tabs. Coalesce a burst into one reload.
    var refreshTimer = null, pendingRefresh = { accounts: false, list: false };
    function scheduleRefresh(accounts, list) {
        pendingRefresh.accounts = pendingRefresh.accounts || accounts;
        pendingRefresh.list = pendingRefresh.list || list;
        clearTimeout(refreshTimer);
        refreshTimer = setTimeout(function () {
            var todo = pendingRefresh;
            pendingRefresh = { accounts: false, list: false };
            if (todo.accounts) loadAccounts();
            if (todo.list) loadConversations();
        }, 300);
    }

    // ── SignalR realtime ─────────────────────────────────────────────────────
    function connectSignalR() {
        if (typeof signalR === 'undefined') return;

        state.hub = new signalR.HubConnectionBuilder()
            .withUrl('/hubs/inbox')
            .withAutomaticReconnect()
            .build();

        state.hub.on('NewMessage', function (payload) {
            if (payload.conversationId === state.selectedConversationId) {
                var container = document.getElementById('chat-messages');
                if (container) appendBubble(container, payload);
                if (payload.direction === 1) {
                    markRead(payload.conversationId);
                    // The customer just wrote — the 24-hour window is open again
                    var sel = state.selectedConversation;
                    if (sel && sel.id === payload.conversationId && !sel.canSendFreeText) {
                        sel.canSendFreeText = true;
                        sel.windowClosesAt = new Date(Date.now() + 24 * 3600 * 1000).toISOString();
                        applyWindowState(sel);
                    }
                }
            }
            scheduleRefresh(true, true);
        });

        state.hub.on('MessageStatusUpdated', function (payload) { updateBubbleStatus(payload); });
        state.hub.on('MessageTranscribed', function (payload) { showTranscript(payload); });

        state.hub.on('UnreadCountUpdated', function (payload) {
            var conv = state.conversations.find(function (c) { return c.id === payload.conversationId; });
            if (conv) { conv.unreadCount = payload.unreadCount; renderConversationList(); }
            scheduleRefresh(true, !conv);
        });

        state.hub.on('ConversationAssigned', function () { scheduleRefresh(false, true); });
        state.hub.on('ConversationUpdated', function (payload) {
            scheduleRefresh(false, true);
            // Re-render the open chat for changes made elsewhere — but not over the user's unsaved
            // edits, and not right after their own save (keeps the "saved" confirmation visible)
            var justSaved = Date.now() - (state.panelSavedAt || 0) < 4000;
            if (payload.conversationId === state.selectedConversationId && !state.panelDirty && !justSaved)
                selectConversation(payload.conversationId);
        });

        state.hub.start().catch(function () { /* SignalR is a progressive enhancement — polling fallback below still runs */ });
    }

    function watchConversation(id) {
        if (state.hub && state.hub.state === 'Connected') {
            state.hub.invoke('WatchConversation', id).catch(function () { /* ignore */ });
        }
    }

    // ── Wiring ───────────────────────────────────────────────────────────────
    function bindEvents() {
        document.getElementById('country-filter-row').addEventListener('click', function (e) {
            var chip = e.target.closest('[data-country]');
            if (!chip) return;
            state.countryFilter = chip.dataset.country;
            document.querySelectorAll('#country-filter-row [data-country]').forEach(function (c) {
                var selected = c.dataset.country === state.countryFilter;
                c.classList.toggle('active', selected);
                c.setAttribute('aria-pressed', selected ? 'true' : 'false');
            });
            loadConversations();
        });
        document.getElementById('filter-row').addEventListener('click', function (e) {
            var chip = e.target.closest('.inbox-filter-chip');
            if (!chip) return;
            setFilterChip(chip.dataset.filter);
            loadConversations();
        });

        document.getElementById('conv-search').addEventListener('input', function (e) {
            clearTimeout(state.searchDebounce);
            var value = e.target.value;
            state.searchDebounce = setTimeout(function () { state.searchTerm = value; loadConversations(); }, 300);
        });

        var input = document.getElementById('composer-input');
        // Phones have no Shift key and the long hint wraps — keep it short there
        if (IS_MOBILE) input.placeholder = 'اكتب رسالة...';
        input.addEventListener('input', function () { autoGrow(input); updateComposerButton(); });
        updateComposerButton();

        // attachments
        document.getElementById('composer-attach-btn').addEventListener('click', function () { document.getElementById('composer-file').click(); });
        document.getElementById('composer-camera-btn').addEventListener('click', function () { document.getElementById('composer-camera').click(); });
        ['composer-file', 'composer-camera'].forEach(function (id) {
            document.getElementById(id).addEventListener('change', function (e) {
                var file = e.target.files && e.target.files[0];
                e.target.value = '';
                if (file) openMediaPreview(file);
            });
        });
        document.getElementById('media-preview-cancel').addEventListener('click', closeMediaPreview);
        document.getElementById('media-preview-send').addEventListener('click', sendPreviewedMedia);
        document.getElementById('media-preview-caption').addEventListener('keydown', function (e) {
            if (e.key === 'Enter') { e.preventDefault(); sendPreviewedMedia(); }
        });

        // voice notes
        document.getElementById('recorder-cancel').addEventListener('click', function () { stopRecording(true); });
        document.getElementById('recorder-send').addEventListener('click', function () { stopRecording(false); });
        document.getElementById('recorder-pause').addEventListener('click', togglePauseRecording);
        document.getElementById('window-template-btn').addEventListener('click', openTemplates);
        document.getElementById('recorder-play').addEventListener('click', toggleRecordPreview);
        // Leaving the page (another menu item, closing the tab) stops the microphone
        window.addEventListener('pagehide', function () { if (recorder) stopRecording(true); });

        // voice-note players inside bubbles
        document.getElementById('chat-messages').addEventListener('click', function (e) {
            var note = e.target.closest('.voice-note');
            if (!note) return;
            if (e.target.closest('.vn-play')) toggleVoiceNote(note);
            else if (e.target.closest('.vn-track')) seekVoiceNote(note, e.clientX);
        });
        input.addEventListener('keydown', function (e) {
            if (e.key === 'Enter' && !e.shiftKey) {
                e.preventDefault();
                sendMessage();
            }
        });
        document.getElementById('composer-send-btn').addEventListener('click', function () {
            if (document.getElementById('composer-input').value.trim()) sendMessage();
            else startRecording();
        });

        document.getElementById('chat-messages').addEventListener('scroll', function (e) {
            if (e.target.scrollTop < 60) loadMessages(false);
        });
        document.getElementById('conversation-list').addEventListener('scroll', function (e) {
            var el = e.target;
            if (el.scrollTop + el.clientHeight > el.scrollHeight - 300) loadMoreConversations();
        });

        // Lightweight fallback so the list/badges stay fresh even if SignalR can't connect
        // (e.g. behind a proxy that blocks WebSockets) — matches the existing 30s notif poll.
        setInterval(function () {
            if (state.hub && state.hub.state === 'Connected') return; // realtime already keeps it fresh
            loadAccounts();
            if (!state.selectedConversationId) loadConversations();
        }, 30000);

        window.addEventListener('resize', function () { IS_MOBILE = window.matchMedia('(max-width: 991px)').matches; });
    }

    function init() {
        if (!USER.isOrgWide) document.getElementById('inbox-app').classList.add('is-agent');
        if (USER.canAssign || USER.readOnly) {
            var filters = new URLSearchParams(location.search);
            if (filters.get('team')) state.agentFilter = 'team:' + filters.get('team');
            else if (filters.get('agent')) state.agentFilter = 'agent:' + filters.get('agent');
        }
        // From the "deactivated — chats waiting" notification
        if (USER.canAssign && new URLSearchParams(location.search).get('f') === 'pending') state.agentFilter = 'unassigned';
        loadAccounts();
        loadConversations();
        bindEvents();
        initAgentFilter();
        connectSignalR();

        var linked = new URLSearchParams(location.search).get('c');
        if (linked) selectConversation(linked);
    }

    document.addEventListener('DOMContentLoaded', init);

    // ── Transfer a chat to another salesperson (admin / team leaders / head) ──
    async function openTransfer() {
        var c = state.selectedConversation;
        if (!c || !USER.canAssign) return;
        var agents = await getAgents();
        var aiTransfer = null;
        if (String(USER.role) === '1') {
            try { aiTransfer = await api('/api/ai-sales/conversations/' + c.id + '/transfer-options'); }
            catch (_) { /* Human transfers remain available when AI setup is unavailable. */ }
        }

        document.getElementById('transfer-current').innerHTML = 'المسؤول دلوقتي: <strong>' +
            esc(c.assignedSalesAgentName || 'غير مخصص') + '</strong>';
        var search = document.getElementById('transfer-search');
        search.value = '';

        // Group by team, the current holder left out
        var groups = {}, order = [];
        agents.forEach(function (a) {
            if (a.id === c.assignedSalesAgentId) return;
            var key = a.managerName ? 'فريق ' + a.managerName : 'بدون فريق';
            if (!groups[key]) { groups[key] = []; order.push(key); }
            groups[key].push(a);
        });
        order.sort(function (x, y) { return x === 'بدون فريق' ? 1 : y === 'بدون فريق' ? -1 : x.localeCompare(y, 'ar'); });

        var list = document.getElementById('transfer-list');
        list.innerHTML = order.map(function (key) {
            return '<div class="transfer-group">' + esc(key) + '</div>' + groups[key].map(function (a) {
                return '<button type="button" class="transfer-item" data-id="' + esc(a.id) + '" data-name="' + esc(a.fullName) + '">' +
                    '<span class="conv-avatar">' + initials(a.fullName) + '</span><span class="transfer-name">' + esc(a.fullName) + '</span>' +
                    '<i class="bi bi-chevron-left"></i></button>';
            }).join('');
        }).join('') || '<div class="text-muted text-center py-3">مفيش موظفين تانيين</div>';
        if (aiTransfer) {
            var aiGroup = document.createElement('div');
            aiGroup.className = 'transfer-group'; aiGroup.textContent = 'مساعد المبيعات بالذكاء الاصطناعي';
            list.prepend(aiGroup);
            (aiTransfer.agents || []).forEach(function (a) {
                var b = document.createElement('button'); b.type = 'button'; b.className = 'transfer-item';
                b.dataset.id = a.id; b.dataset.name = a.displayName; b.dataset.ai = 'true';
                b.disabled = !aiTransfer.enabled || !a.available || !!aiTransfer.currentAgentId;
                var avatar = document.createElement('span'); avatar.className = 'conv-avatar'; avatar.textContent = '🤖';
                var name = document.createElement('span'); name.className = 'transfer-name';
                name.textContent = a.displayName + (a.id === aiTransfer.currentAgentId ? ' — المسؤول الحالي' : a.paused ? ' — متوقف مؤقتًا' : !a.available ? ' — مكتمل العدد' : '');
                b.append(avatar, name); aiGroup.after(b);
            });
            if (!aiTransfer.agents?.length || !aiTransfer.enabled) {
                var help = document.createElement('a'); help.className = 'd-block p-2'; help.href = '/AiSalesAdmin/Index';
                help.textContent = 'إعداد مساعد المبيعات وتفعيله لهذا الحساب'; aiGroup.after(help);
            }
        }

        search.oninput = function () {
            var q = search.value.trim().toLowerCase();
            list.querySelectorAll('.transfer-item').forEach(function (b) {
                b.style.display = !q || b.dataset.name.toLowerCase().indexOf(q) !== -1 ? '' : 'none';
            });
        };
        // Two views in the popup: pick a person, then confirm
        var confirmBox = document.getElementById('transfer-confirm');
        var pickParts = [list, search, document.getElementById('transfer-current'), document.querySelector('#transferModal .transfer-note')];
        function showPick() { confirmBox.hidden = true; pickParts.forEach(function (el) { if (el) el.hidden = false; }); }
        showPick();

        list.onclick = function (e) {
            var item = e.target.closest('.transfer-item');
            if (!item || item.disabled) return;
            var customer = (c.contactName && c.contactName.replace(/[.\s]/g, '')) ? c.contactName : c.contactPhone;
            document.getElementById('tc-from').textContent = initials(c.assignedSalesAgentName || '؟');
            document.getElementById('tc-to').textContent = initials(item.dataset.name);
            document.getElementById('tc-text').innerHTML = 'تحويل محادثة <strong>' + esc(customer) + '</strong><br>من <strong>' +
                esc(c.assignedSalesAgentName || 'غير مخصص') + '</strong> إلى <strong>' + esc(item.dataset.name) + '</strong>؟';
            if (item.dataset.ai) document.getElementById('tc-text').append(document.createElement('br'),
                document.createTextNode('سيتم تحويل هذه المحادثة فقط مع الاحتفاظ بمسؤول ملف العميل. الرد التلقائي يخضع لإعدادات التفعيل الحالية.'));
            document.getElementById('tc-error').hidden = true;
            pickParts.forEach(function (el) { if (el) el.hidden = true; });
            confirmBox.hidden = false;
            document.getElementById('tc-back').onclick = showPick;
            document.getElementById('tc-ok').onclick = function () { doTransfer(item); };
        };

        async function doTransfer(item) {
            var okBtn = document.getElementById('tc-ok');
            okBtn.disabled = true;
            okBtn.innerHTML = '<span class="spinner-border spinner-border-sm"></span> جارٍ التحويل...';
            try {
                var res = item.dataset.ai
                    ? await api('/api/ai-sales/conversations/' + c.id + '/assign', { method: 'POST', headers: { 'Idempotency-Key': 'inbox-ai:' + c.id + ':' + aiTransfer.version + ':' + item.dataset.id }, body: JSON.stringify({ agentId: item.dataset.id, expectedVersion: aiTransfer.version }) })
                    : await api('/api/conversations/' + c.id + '/assign', { method: 'POST', body: JSON.stringify({ agentId: item.dataset.id }) });
                modal.hide();
                if (state.selectedConversationId === c.id) {
                    var detail = await api('/api/conversations/' + c.id);
                    state.selectedConversation = detail;
                    state.panelDirty = false;
                    renderChatHeader(detail);
                    renderCustomerPanel(detail);
                }
                loadConversations();
                refreshPendingCount();
                showToast('تم تحويل المحادثة لـ ' + item.dataset.name + (res && res.leadMoved ? ' (ومعها ملف العميل)' : ''));
            } catch (err) {
                var box = document.getElementById('tc-error');
                box.textContent = 'تعذر التحويل' + (err.body && err.body.error ? ': ' + err.body.error : '');
                box.hidden = false;
            } finally {
                okBtn.disabled = false;
                okBtn.innerHTML = '<i class="bi bi-check-lg"></i> تأكيد التحويل';
            }
        }

        // Lift the popup out of the inbox layout so its full-screen mobile container can't clip or cover it
        var modalEl = document.getElementById('transferModal');
        if (modalEl.parentElement !== document.body) document.body.appendChild(modalEl);
        var modal = bootstrap.Modal.getOrCreateInstance(modalEl);
        modal.show();
        if (!IS_MOBILE) setTimeout(function () { search.focus(); }, 300);
    }

    // How many chats wait for someone to be assigned (after a salesperson was deactivated)
    async function refreshPendingCount() {
        var opt = document.getElementById('pending-option');
        if (!opt) return;
        try {
            var data = await api('/api/conversations?assigned=unassigned');
            opt.textContent = '⏳ في انتظار التعيين' + (data.totalCount ? ' (' + data.totalCount + ')' : '');
        } catch (e) { /* keep the plain label */ }
    }

    function showToast(text) {
        var t = document.getElementById('inbox-toast');
        if (!t) {
            t = document.createElement('div');
            t.id = 'inbox-toast';
            t.className = 'inbox-toast';
            document.body.appendChild(t);
        }
        t.textContent = text;
        t.classList.add('show');
        clearTimeout(t._timer);
        t._timer = setTimeout(function () { t.classList.remove('show'); }, 3500);
    }

    // ── Forward a message into another chat ─────────────────────────────────
    async function openForward(messageId) {
        var source = state.selectedConversation;
        if (!source) return;
        var modalEl = document.getElementById('forwardModal');
        if (modalEl.parentElement !== document.body) document.body.appendChild(modalEl);
        var modal = bootstrap.Modal.getOrCreateInstance(modalEl);
        var list = document.getElementById('forward-list'), search = document.getElementById('forward-search');
        var confirmBox = document.getElementById('forward-confirm'), errorBox = document.getElementById('fc-error');
        var row = document.querySelector('.chat-bubble-row[data-message-id="' + messageId + '"] .chat-bubble');
        document.getElementById('forward-preview').innerHTML = row ? row.innerHTML : '';

        function showPick() { confirmBox.hidden = true; list.hidden = false; search.hidden = false; }
        showPick();
        search.value = '';

        async function load(term) {
            list.innerHTML = '<div class="text-muted text-center py-3"><span class="spinner-border spinner-border-sm"></span></div>';
            try {
                var data = await api('/api/conversations?' + new URLSearchParams(term ? { search: term } : {}).toString());
                var items = (data.items || []).filter(function (c) { return c.id !== source.id; });
                list.innerHTML = items.length ? items.map(function (c) {
                    var name = (c.contactName && c.contactName.replace(/[.\s]/g, '')) ? c.contactName : c.contactPhone;
                    return '<button type="button" class="transfer-item" data-id="' + esc(c.id) + '" data-name="' + esc(name) + '">' +
                        '<span class="conv-avatar">' + initials(name) + '</span>' +
                        '<span class="transfer-name">' + esc(name) + '<small class="d-block text-muted" dir="ltr" style="text-align:right">' + esc(c.contactPhone || '') + '</small></span>' +
                        '<i class="bi bi-chevron-left"></i></button>';
                }).join('') : '<div class="text-muted text-center py-3">مفيش محادثات</div>';
            } catch (e) { list.innerHTML = '<div class="text-danger text-center py-3">تعذر تحميل المحادثات</div>'; }
        }
        var debounce = null;
        search.oninput = function () { clearTimeout(debounce); debounce = setTimeout(function () { load(search.value.trim()); }, 300); };
        load('');

        list.onclick = function (e) {
            var item = e.target.closest('.transfer-item');
            if (!item) return;
            document.getElementById('fc-text').innerHTML = 'تحويل الرسالة دي لـ <strong>' + esc(item.dataset.name) + '</strong>؟';
            errorBox.hidden = true;
            list.hidden = true; search.hidden = true; confirmBox.hidden = false;
            document.getElementById('fc-back').onclick = showPick;
            var ok = document.getElementById('fc-ok');
            ok.onclick = async function () {
                ok.disabled = true;
                ok.innerHTML = '<span class="spinner-border spinner-border-sm"></span> جارٍ التحويل...';
                try {
                    await api('/api/conversations/' + item.dataset.id + '/forward', {
                        method: 'POST', body: JSON.stringify({ sourceConversationId: source.id, messageId: messageId })
                    });
                    modal.hide();
                    loadConversations();
                    showToast('تم تحويل الرسالة لـ ' + item.dataset.name);
                } catch (err) {
                    errorBox.textContent = (err.body && err.body.error) || 'تعذر التحويل';
                    errorBox.hidden = false;
                } finally {
                    ok.disabled = false;
                    ok.innerHTML = '<i class="bi bi-forward-fill"></i> تحويل';
                }
            };
        };
        modal.show();
    }

    document.addEventListener('click', function (e) {
        var btn = e.target.closest('.bubble-forward-btn');
        if (btn) { e.stopPropagation(); openForward(btn.dataset.forward); }
    });

    window.Inbox = { showScreen: showScreen, openTransfer: openTransfer, openForward: openForward };
})();
