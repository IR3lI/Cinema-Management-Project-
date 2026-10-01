(function (global) {
    'use strict';

    /**
     * Deep-clone layout snapshots using structuredClone when available.
     * Falls back to JSON serialization for older browser contexts.
     */
    function deepCloneLayout(value) {
        if (typeof global.structuredClone === 'function') {
            return global.structuredClone(value);
        }
        return JSON.parse(JSON.stringify(value));
    }

    /**
     * Creates a bounded Memento history controller (Undo / Redo) for 2D seat layout builders.
     */
    function createSeatLayoutHistory(options) {
        const {
            maxHistory = 50,
            capture,
            restore,
            undoBtnId = 'btnUndo',
            redoBtnId = 'btnRedo',
            undoBadgeId = 'undoCountBadge',
            redoBadgeId = 'redoCountBadge',
            onUndo,
            onRedo
        } = options || {};

        if (typeof capture !== 'function' || typeof restore !== 'function') {
            throw new Error('createSeatLayoutHistory requires capture() and restore() callbacks.');
        }

        const undoStack = [];
        const redoStack = [];

        function pushBounded(stack, snapshot) {
            stack.push(snapshot);
            if (stack.length > maxHistory) {
                stack.shift();
            }
        }

        function updateButtons() {
            const btnUndo = document.getElementById(undoBtnId);
            const btnRedo = document.getElementById(redoBtnId);
            const undoBadge = document.getElementById(undoBadgeId);
            const redoBadge = document.getElementById(redoBadgeId);

            const undoCount = undoStack.length;
            const redoCount = redoStack.length;

            if (btnUndo) {
                btnUndo.disabled = undoCount === 0;
                btnUndo.setAttribute(
                    'aria-label',
                    undoCount > 0 ? `Hoàn tác (${undoCount} bước) (Ctrl+Z)` : 'Hoàn tác (Ctrl+Z)'
                );
            }
            if (btnRedo) {
                btnRedo.disabled = redoCount === 0;
                btnRedo.setAttribute(
                    'aria-label',
                    redoCount > 0 ? `Làm lại (${redoCount} bước) (Ctrl+Y)` : 'Làm lại (Ctrl+Y)'
                );
            }
            if (undoBadge) {
                undoBadge.textContent = undoCount;
                undoBadge.classList.toggle('d-none', undoCount === 0);
            }
            if (redoBadge) {
                redoBadge.textContent = redoCount;
                redoBadge.classList.toggle('d-none', redoCount === 0);
            }
        }

        function push() {
            pushBounded(undoStack, capture());
            redoStack.length = 0;
            updateButtons();
        }

        function undo() {
            if (undoStack.length === 0) return false;
            pushBounded(redoStack, capture());
            const prev = undoStack.pop();
            restore(prev);
            updateButtons();
            if (typeof onUndo === 'function') onUndo();
            return true;
        }

        function redo() {
            if (redoStack.length === 0) return false;
            pushBounded(undoStack, capture());
            const next = redoStack.pop();
            restore(next);
            updateButtons();
            if (typeof onRedo === 'function') onRedo();
            return true;
        }

        function bindShortcuts(target = document) {
            target.addEventListener('keydown', (e) => {
                if (e.isComposing) return;

                const active = document.activeElement;
                const tag = active ? active.tagName.toUpperCase() : '';
                if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || active?.isContentEditable) {
                    return;
                }

                if (!(e.ctrlKey || e.metaKey) || e.altKey) return;

                const key = (e.key || '').toLowerCase();
                if (key === 'z' && !e.shiftKey) {
                    e.preventDefault();
                    undo();
                } else if ((e.ctrlKey && !e.metaKey && !e.shiftKey && key === 'y') || (key === 'z' && e.shiftKey)) {
                    e.preventDefault();
                    redo();
                }
            });
        }

        return {
            push,
            undo,
            redo,
            updateButtons,
            bindShortcuts,
            getCounts: () => ({ undo: undoStack.length, redo: redoStack.length })
        };
    }

    global.deepCloneLayout = deepCloneLayout;
    global.createSeatLayoutHistory = createSeatLayoutHistory;
})(window);
