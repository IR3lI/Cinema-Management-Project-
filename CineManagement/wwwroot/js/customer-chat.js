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
