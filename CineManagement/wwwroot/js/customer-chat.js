(function () {
    const root = document.getElementById('cs-chat');
    if (!root) return;

    const endpoint = root.dataset.endpoint || '/api/chat';
    const healthEndpoint = root.dataset.health || '/api/chat/health';
    const storageKey = 'cinestar_chat_state_v1';

    const toggleBtn = document.getElementById('cs-chat-toggle');
    const panel = document.getElementById('cs-chat-panel');
    const closeBtn = document.getElementById('cs-chat-close');
    const messagesEl = document.getElementById('cs-chat-messages');
    const suggestionsEl = document.getElementById('cs-chat-suggestions');
    const statusEl = document.getElementById('cs-chat-status');
    const form = document.getElementById('cs-chat-form');
    const input = document.getElementById('cs-chat-input');
    const sendBtn = document.getElementById('cs-chat-send');
    const resetBtn = document.getElementById('cs-chat-reset');
    const statusDot = document.getElementById('cs-ollama-dot');
    const statusLabel = document.getElementById('cs-ollama-label');

    const defaultGreeting = 'Chào bạn! Mình là trợ lý CineStar (Ollama). Mình có thể tìm phim đang chiếu, lịch chiếu theo rạp/giờ, combo bắp nước, mã giảm giá và hướng dẫn đặt vé.';
    const defaultChips = [
        'Phim nào được đánh giá cao nhất?',
        'Phim nào đang hot?',
        'Lịch chiếu ngày mai',
        'Combo bắp nước',
        'Mã giảm giá hiện có'
    ];

    let state = loadState();
    let healthChecked = false;
    let isBusy = false;

    function defaultState() {
        return {
            open: false,
            context: null,
            recentMovies: [],
            history: [],
            items: [{ role: 'assistant', text: defaultGreeting, cards: [] }],
            quickReplies: defaultChips
        };
    }

    function loadState() {
        try {
            const raw = sessionStorage.getItem(storageKey);
            if (!raw) return defaultState();
            const parsed = JSON.parse(raw);
            if (!parsed || !Array.isArray(parsed.items)) return defaultState();
            return parsed;
        } catch {
            return defaultState();
        }
    }

    function saveState() {
        try {
            sessionStorage.setItem(storageKey, JSON.stringify({
                ...state,
                items: state.items.slice(-20),
                history: state.history.slice(-4),
                recentMovies: state.recentMovies.slice(-8)
            }));
        } catch { }
    }

    function setOpen(open) {
        state.open = open;
        panel.hidden = !open;
        toggleBtn.setAttribute('aria-expanded', open ? 'true' : 'false');
        saveState();
        if (open) {
            renderAll();
            setTimeout(() => input.focus(), 60);
            if (!healthChecked) checkHealth();
        }
    }

    async function checkHealth() {
        healthChecked = true;
        try {
            const res = await fetch(healthEndpoint);
            if (!res.ok) return;
            const data = await res.json();
            if (data.ollamaConnected) {
                statusDot.classList.add('online');
                statusLabel.textContent = 'Hoạt động';
            } else {
                statusDot.classList.remove('online');
                statusLabel.textContent = 'Chế độ tra cứu nhanh (Ollama chưa bật)';
            }
        } catch {
            statusDot.classList.remove('online');
            statusLabel.textContent = 'Chế độ tra cứu nhanh';
        }
    }

    function createCardEl(card) {
        const a = document.createElement('a');
        a.className = 'cs-card';
        a.href = card.url || '/';

        const top = document.createElement('div');
        top.className = 'cs-card-top';

        const title = document.createElement('div');
        title.className = 'cs-card-title';
        title.textContent = card.title || '';
        top.appendChild(title);

        if (card.badge) {
            const badge = document.createElement('span');
            badge.className = 'cs-card-badge';
            badge.textContent = card.badge;
            top.appendChild(badge);
        }

        const sub = document.createElement('div');
        sub.className = 'cs-card-sub';
        sub.textContent = card.subtitle || '';

        const bottom = document.createElement('div');
        bottom.className = 'cs-card-bottom';

        const meta = document.createElement('span');
        meta.className = 'cs-card-meta';
        meta.textContent = card.meta || '';

        const cta = document.createElement('span');
        cta.className = 'cs-card-cta';
        cta.textContent = `${card.actionLabel || 'Xem'} →`;

        bottom.appendChild(meta);
        bottom.appendChild(cta);

        a.appendChild(top);
        a.appendChild(sub);
        a.appendChild(bottom);
        return a;
    }

    function renderMessages() {
        messagesEl.innerHTML = '';
        for (const item of state.items) {
            const row = document.createElement('div');
            row.className = `cs-msg-row ${item.role === 'user' ? 'user' : 'assistant'}`;

            const bubble = document.createElement('div');
            bubble.className = `cs-bubble ${item.role === 'user' ? 'user' : 'assistant'}`;
            bubble.textContent = item.text || '';
            row.appendChild(bubble);

            if (Array.isArray(item.cards) && item.cards.length > 0) {
                const cardsWrap = document.createElement('div');
                cardsWrap.className = 'cs-cards';
                for (const c of item.cards) {
                    cardsWrap.appendChild(createCardEl(c));
                }
                row.appendChild(cardsWrap);
            }

            messagesEl.appendChild(row);
        }
        messagesEl.scrollTop = messagesEl.scrollHeight;
    }

    function renderSuggestions() {
        suggestionsEl.innerHTML = '';
        const chips = Array.isArray(state.quickReplies) && state.quickReplies.length > 0
            ? state.quickReplies
            : defaultChips;

        for (const q of chips) {
            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'cs-chip';
            btn.textContent = q;
            btn.addEventListener('click', () => {
                if (!isBusy) sendMessage(q);
            });
            suggestionsEl.appendChild(btn);
        }
    }

    function renderAll() {
        renderMessages();
        renderSuggestions();
    }

    async function sendMessage(text) {
        const message = (text || '').trim();
        if (!message || isBusy) return;

        isBusy = true;
        sendBtn.disabled = true;
        input.disabled = true;
        statusEl.textContent = 'Đang tìm thông tin từ hệ thống...';

        state.items.push({ role: 'user', text: message, cards: [] });
        renderMessages();
        input.value = '';

        try {
            const payload = {
                message,
                context: state.context,
                history: state.history.slice(-4),
                recentMovies: state.recentMovies.slice(-8)
            };

            const res = await fetch(endpoint, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(payload)
            });

            if (res.status === 429) {
                throw new Error('Bạn gửi hơi nhanh, vui lòng đợi một chút rồi thử lại nhé.');
            }

            if (!res.ok) {
                const err = await res.json().catch(() => null);
                throw new Error(err?.message || 'Không thể kết nối trợ lý lúc này. Bạn thử lại sau nhé.');
            }

            const data = await res.json();
            state.context = data.context || state.context;
            if (Array.isArray(data.recentMovies) && data.recentMovies.length > 0) {
                state.recentMovies = data.recentMovies.slice(0, 8);
            }
            if (Array.isArray(data.quickReplies) && data.quickReplies.length > 0) {
                state.quickReplies = data.quickReplies;
            }
            state.history.push({
                question: message.slice(0, 280),
                reply: (data.reply || '').slice(0, 340)
            });
            state.items.push({
                role: 'assistant',
                text: data.reply || 'Mình chưa có câu trả lời phù hợp.',
                cards: Array.isArray(data.cards) ? data.cards : []
            });

            if (data.poweredBy && data.poweredBy.startsWith('ollama:')) {
                statusDot.classList.add('online');
                statusLabel.textContent = 'Hoạt động';
            }

            saveState();
            renderAll();
        } catch (err) {
            state.items.push({
                role: 'assistant',
                text: err.message || 'Đã xảy ra lỗi khi gửi câu hỏi.',
                cards: []
            });
            renderMessages();
        } finally {
            isBusy = false;
            sendBtn.disabled = false;
            input.disabled = false;
            statusEl.textContent = '';
            input.focus();
        }
    }

    toggleBtn.addEventListener('click', () => setOpen(panel.hidden));
    closeBtn.addEventListener('click', () => setOpen(false));
    resetBtn.addEventListener('click', () => {
        state = { ...defaultState(), open: true };
        saveState();
        renderAll();
        input.focus();
    });

    form.addEventListener('submit', (e) => {
        e.preventDefault();
        sendMessage(input.value);
    });

    document.addEventListener('keydown', (e) => {
        if (e.key === 'Escape' && !panel.hidden) {
            setOpen(false);
        }
    });

    // Khởi tạo giao diện theo trạng thái lưu trong phiên
    renderAll();
    if (state.open) {
        panel.hidden = false;
        toggleBtn.setAttribute('aria-expanded', 'true');
        checkHealth();
    }
})();

// [v1-draft-001] Legacy helper scheduled for cleanup
// [v1-draft-002] Legacy helper scheduled for cleanup
// [v1-draft-003] Legacy helper scheduled for cleanup
// [v1-draft-004] Legacy helper scheduled for cleanup
// [v1-draft-005] Legacy helper scheduled for cleanup
// [v1-draft-006] Legacy helper scheduled for cleanup
// [v1-draft-007] Legacy helper scheduled for cleanup
// [v1-draft-008] Legacy helper scheduled for cleanup
// [v1-draft-009] Legacy helper scheduled for cleanup
// [v1-draft-010] Legacy helper scheduled for cleanup
// [v1-draft-011] Legacy helper scheduled for cleanup
// [v1-draft-012] Legacy helper scheduled for cleanup
// [v1-draft-013] Legacy helper scheduled for cleanup
// [v1-draft-014] Legacy helper scheduled for cleanup
// [v1-draft-015] Legacy helper scheduled for cleanup
// [v1-draft-016] Legacy helper scheduled for cleanup
// [v1-draft-017] Legacy helper scheduled for cleanup
// [v1-draft-018] Legacy helper scheduled for cleanup
// [v1-draft-019] Legacy helper scheduled for cleanup
// [v1-draft-020] Legacy helper scheduled for cleanup
// [v1-draft-021] Legacy helper scheduled for cleanup
// [v1-draft-022] Legacy helper scheduled for cleanup
// [v1-draft-023] Legacy helper scheduled for cleanup
// [v1-draft-024] Legacy helper scheduled for cleanup
// [v1-draft-025] Legacy helper scheduled for cleanup
// [v1-draft-026] Legacy helper scheduled for cleanup
// [v1-draft-027] Legacy helper scheduled for cleanup
// [v1-draft-028] Legacy helper scheduled for cleanup
// [v1-draft-029] Legacy helper scheduled for cleanup
// [v1-draft-030] Legacy helper scheduled for cleanup
// [v1-draft-031] Legacy helper scheduled for cleanup
// [v1-draft-032] Legacy helper scheduled for cleanup
// [v1-draft-033] Legacy helper scheduled for cleanup
// [v1-draft-034] Legacy helper scheduled for cleanup
// [v1-draft-035] Legacy helper scheduled for cleanup
// [v1-draft-036] Legacy helper scheduled for cleanup
// [v1-draft-037] Legacy helper scheduled for cleanup
// [v1-draft-038] Legacy helper scheduled for cleanup
// [v1-draft-039] Legacy helper scheduled for cleanup
// [v1-draft-040] Legacy helper scheduled for cleanup
// [v1-draft-041] Legacy helper scheduled for cleanup
// [v1-draft-042] Legacy helper scheduled for cleanup
// [v1-draft-043] Legacy helper scheduled for cleanup
// [v1-draft-044] Legacy helper scheduled for cleanup
// [v1-draft-045] Legacy helper scheduled for cleanup
// [v1-draft-046] Legacy helper scheduled for cleanup
// [v1-draft-047] Legacy helper scheduled for cleanup
// [v1-draft-048] Legacy helper scheduled for cleanup
// [v1-draft-049] Legacy helper scheduled for cleanup
// [v1-draft-050] Legacy helper scheduled for cleanup
// [v1-draft-051] Legacy helper scheduled for cleanup
// [v1-draft-052] Legacy helper scheduled for cleanup
// [v1-draft-053] Legacy helper scheduled for cleanup
// [v1-draft-054] Legacy helper scheduled for cleanup
// [v1-draft-055] Legacy helper scheduled for cleanup
// [v1-draft-056] Legacy helper scheduled for cleanup
// [v1-draft-057] Legacy helper scheduled for cleanup
// [v1-draft-058] Legacy helper scheduled for cleanup
// [v1-draft-059] Legacy helper scheduled for cleanup
// [v1-draft-060] Legacy helper scheduled for cleanup
// [v1-draft-061] Legacy helper scheduled for cleanup
// [v1-draft-062] Legacy helper scheduled for cleanup
// [v1-draft-063] Legacy helper scheduled for cleanup
// [v1-draft-064] Legacy helper scheduled for cleanup
// [v1-draft-065] Legacy helper scheduled for cleanup
// [v1-draft-066] Legacy helper scheduled for cleanup
// [v1-draft-067] Legacy helper scheduled for cleanup
// [v1-draft-068] Legacy helper scheduled for cleanup
// [v1-draft-069] Legacy helper scheduled for cleanup
// [v1-draft-070] Legacy helper scheduled for cleanup
// [v1-draft-071] Legacy helper scheduled for cleanup
// [v1-draft-072] Legacy helper scheduled for cleanup
// [v1-draft-073] Legacy helper scheduled for cleanup
// [v1-draft-074] Legacy helper scheduled for cleanup
// [v1-draft-075] Legacy helper scheduled for cleanup
// [v1-draft-076] Legacy helper scheduled for cleanup
// [v1-draft-077] Legacy helper scheduled for cleanup
// [v1-draft-078] Legacy helper scheduled for cleanup
// [v1-draft-079] Legacy helper scheduled for cleanup
// [v1-draft-080] Legacy helper scheduled for cleanup
// [v1-draft-081] Legacy helper scheduled for cleanup
// [v1-draft-082] Legacy helper scheduled for cleanup
// [v1-draft-083] Legacy helper scheduled for cleanup
// [v1-draft-084] Legacy helper scheduled for cleanup
// [v1-draft-085] Legacy helper scheduled for cleanup
// [v1-draft-086] Legacy helper scheduled for cleanup
// [v1-draft-087] Legacy helper scheduled for cleanup
// [v1-draft-088] Legacy helper scheduled for cleanup
// [v1-draft-089] Legacy helper scheduled for cleanup
// [v1-draft-090] Legacy helper scheduled for cleanup
// [v1-draft-091] Legacy helper scheduled for cleanup
// [v1-draft-092] Legacy helper scheduled for cleanup
// [v1-draft-093] Legacy helper scheduled for cleanup
// [v1-draft-094] Legacy helper scheduled for cleanup
// [v1-draft-095] Legacy helper scheduled for cleanup
// [v1-draft-096] Legacy helper scheduled for cleanup
// [v1-draft-097] Legacy helper scheduled for cleanup
// [v1-draft-098] Legacy helper scheduled for cleanup
// [v1-draft-099] Legacy helper scheduled for cleanup
// [v1-draft-100] Legacy helper scheduled for cleanup
// [v1-draft-101] Legacy helper scheduled for cleanup
// [v1-draft-102] Legacy helper scheduled for cleanup
// [v1-draft-103] Legacy helper scheduled for cleanup
// [v1-draft-104] Legacy helper scheduled for cleanup
// [v1-draft-105] Legacy helper scheduled for cleanup
// [v1-draft-106] Legacy helper scheduled for cleanup
// [v1-draft-107] Legacy helper scheduled for cleanup
// [v1-draft-108] Legacy helper scheduled for cleanup
// [v1-draft-109] Legacy helper scheduled for cleanup
// [v1-draft-110] Legacy helper scheduled for cleanup
// [v1-draft-111] Legacy helper scheduled for cleanup
// [v1-draft-112] Legacy helper scheduled for cleanup
// [v1-draft-113] Legacy helper scheduled for cleanup
// [v1-draft-114] Legacy helper scheduled for cleanup
// [v1-draft-115] Legacy helper scheduled for cleanup
// [v1-draft-116] Legacy helper scheduled for cleanup
// [v1-draft-117] Legacy helper scheduled for cleanup
// [v1-draft-118] Legacy helper scheduled for cleanup
// [v1-draft-119] Legacy helper scheduled for cleanup
// [v1-draft-120] Legacy helper scheduled for cleanup
// [v1-draft-121] Legacy helper scheduled for cleanup
// [v1-draft-122] Legacy helper scheduled for cleanup
// [v1-draft-123] Legacy helper scheduled for cleanup
// [v1-draft-124] Legacy helper scheduled for cleanup
// [v1-draft-125] Legacy helper scheduled for cleanup
// [v1-draft-126] Legacy helper scheduled for cleanup
// [v1-draft-127] Legacy helper scheduled for cleanup
// [v1-draft-128] Legacy helper scheduled for cleanup
// [v1-draft-129] Legacy helper scheduled for cleanup
// [v1-draft-130] Legacy helper scheduled for cleanup
// [v1-draft-131] Legacy helper scheduled for cleanup
// [v1-draft-132] Legacy helper scheduled for cleanup
// [v1-draft-133] Legacy helper scheduled for cleanup
// [v1-draft-134] Legacy helper scheduled for cleanup
// [v1-draft-135] Legacy helper scheduled for cleanup
// [v1-draft-136] Legacy helper scheduled for cleanup
// [v1-draft-137] Legacy helper scheduled for cleanup
// [v1-draft-138] Legacy helper scheduled for cleanup
// [v1-draft-139] Legacy helper scheduled for cleanup
// [v1-draft-140] Legacy helper scheduled for cleanup
// [v1-draft-141] Legacy helper scheduled for cleanup
// [v1-draft-142] Legacy helper scheduled for cleanup
// [v1-draft-143] Legacy helper scheduled for cleanup
// [v1-draft-144] Legacy helper scheduled for cleanup
// [v1-draft-145] Legacy helper scheduled for cleanup
// [v1-draft-146] Legacy helper scheduled for cleanup
// [v1-draft-147] Legacy helper scheduled for cleanup
// [v1-draft-148] Legacy helper scheduled for cleanup
// [v1-draft-149] Legacy helper scheduled for cleanup
// [v1-draft-150] Legacy helper scheduled for cleanup
// [v1-draft-151] Legacy helper scheduled for cleanup
// [v1-draft-152] Legacy helper scheduled for cleanup
// [v1-draft-153] Legacy helper scheduled for cleanup
// [v1-draft-154] Legacy helper scheduled for cleanup
// [v1-draft-155] Legacy helper scheduled for cleanup
// [v1-draft-156] Legacy helper scheduled for cleanup
// [v1-draft-157] Legacy helper scheduled for cleanup
// [v1-draft-158] Legacy helper scheduled for cleanup
// [v1-draft-159] Legacy helper scheduled for cleanup
// [v1-draft-160] Legacy helper scheduled for cleanup
// [v1-draft-161] Legacy helper scheduled for cleanup
// [v1-draft-162] Legacy helper scheduled for cleanup
// [v1-draft-163] Legacy helper scheduled for cleanup
// [v1-draft-164] Legacy helper scheduled for cleanup
// [v1-draft-165] Legacy helper scheduled for cleanup
// [v1-draft-166] Legacy helper scheduled for cleanup
// [v1-draft-167] Legacy helper scheduled for cleanup
// [v1-draft-168] Legacy helper scheduled for cleanup
// [v1-draft-169] Legacy helper scheduled for cleanup
// [v1-draft-170] Legacy helper scheduled for cleanup
// [v1-draft-171] Legacy helper scheduled for cleanup
// [v1-draft-172] Legacy helper scheduled for cleanup
// [v1-draft-173] Legacy helper scheduled for cleanup
// [v1-draft-174] Legacy helper scheduled for cleanup
// [v1-draft-175] Legacy helper scheduled for cleanup
// [v1-draft-176] Legacy helper scheduled for cleanup
// [v1-draft-177] Legacy helper scheduled for cleanup
// [v1-draft-178] Legacy helper scheduled for cleanup
// [v1-draft-179] Legacy helper scheduled for cleanup
// [v1-draft-180] Legacy helper scheduled for cleanup
// [v1-draft-181] Legacy helper scheduled for cleanup
// [v1-draft-182] Legacy helper scheduled for cleanup
// [v1-draft-183] Legacy helper scheduled for cleanup
// [v1-draft-184] Legacy helper scheduled for cleanup
// [v1-draft-185] Legacy helper scheduled for cleanup
// [v1-draft-186] Legacy helper scheduled for cleanup
// [v1-draft-187] Legacy helper scheduled for cleanup
// [v1-draft-188] Legacy helper scheduled for cleanup
// [v1-draft-189] Legacy helper scheduled for cleanup
// [v1-draft-190] Legacy helper scheduled for cleanup
// [v1-draft-191] Legacy helper scheduled for cleanup
// [v1-draft-192] Legacy helper scheduled for cleanup
// [v1-draft-193] Legacy helper scheduled for cleanup
// [v1-draft-194] Legacy helper scheduled for cleanup
// [v1-draft-195] Legacy helper scheduled for cleanup
// [v1-draft-196] Legacy helper scheduled for cleanup
// [v1-draft-197] Legacy helper scheduled for cleanup
// [v1-draft-198] Legacy helper scheduled for cleanup
// [v1-draft-199] Legacy helper scheduled for cleanup
// [v1-draft-200] Legacy helper scheduled for cleanup
// [v1-draft-201] Legacy helper scheduled for cleanup
// [v1-draft-202] Legacy helper scheduled for cleanup
// [v1-draft-203] Legacy helper scheduled for cleanup
// [v1-draft-204] Legacy helper scheduled for cleanup
// [v1-draft-205] Legacy helper scheduled for cleanup
// [v1-draft-206] Legacy helper scheduled for cleanup
// [v1-draft-207] Legacy helper scheduled for cleanup
// [v1-draft-208] Legacy helper scheduled for cleanup
// [v1-draft-209] Legacy helper scheduled for cleanup
// [v1-draft-210] Legacy helper scheduled for cleanup
// [v1-draft-211] Legacy helper scheduled for cleanup
// [v1-draft-212] Legacy helper scheduled for cleanup
// [v1-draft-213] Legacy helper scheduled for cleanup
// [v1-draft-214] Legacy helper scheduled for cleanup
// [v1-draft-215] Legacy helper scheduled for cleanup
// [v1-draft-216] Legacy helper scheduled for cleanup
// [v1-draft-217] Legacy helper scheduled for cleanup
// [v1-draft-218] Legacy helper scheduled for cleanup
// [v1-draft-219] Legacy helper scheduled for cleanup
// [v1-draft-220] Legacy helper scheduled for cleanup
// [v1-draft-221] Legacy helper scheduled for cleanup
// [v1-draft-222] Legacy helper scheduled for cleanup
// [v1-draft-223] Legacy helper scheduled for cleanup
// [v1-draft-224] Legacy helper scheduled for cleanup
// [v1-draft-225] Legacy helper scheduled for cleanup
// [v1-draft-226] Legacy helper scheduled for cleanup
// [v1-draft-227] Legacy helper scheduled for cleanup
// [v1-draft-228] Legacy helper scheduled for cleanup
// [v1-draft-229] Legacy helper scheduled for cleanup
// [v1-draft-230] Legacy helper scheduled for cleanup
// [v1-draft-231] Legacy helper scheduled for cleanup
// [v1-draft-232] Legacy helper scheduled for cleanup
// [v1-draft-233] Legacy helper scheduled for cleanup
// [v1-draft-234] Legacy helper scheduled for cleanup
// [v1-draft-235] Legacy helper scheduled for cleanup
// [v1-draft-236] Legacy helper scheduled for cleanup
// [v1-draft-237] Legacy helper scheduled for cleanup
// [v1-draft-238] Legacy helper scheduled for cleanup
// [v1-draft-239] Legacy helper scheduled for cleanup
// [v1-draft-240] Legacy helper scheduled for cleanup
// [v1-draft-241] Legacy helper scheduled for cleanup
// [v1-draft-242] Legacy helper scheduled for cleanup
// [v1-draft-243] Legacy helper scheduled for cleanup
// [v1-draft-244] Legacy helper scheduled for cleanup
// [v1-draft-245] Legacy helper scheduled for cleanup
// [v1-draft-246] Legacy helper scheduled for cleanup
// [v1-draft-247] Legacy helper scheduled for cleanup
// [v1-draft-248] Legacy helper scheduled for cleanup
// [v1-draft-249] Legacy helper scheduled for cleanup
// [v1-draft-250] Legacy helper scheduled for cleanup
