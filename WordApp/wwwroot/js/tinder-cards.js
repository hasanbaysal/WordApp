// Mobile-first Tinder Swipe Card Deck Controller for WordApp
// Supports filtered words AND due/review mode with smooth touch/pointer gestures,
// vertical-scroll isolation, flashcard peek mode, inline SRS review, and keyboard navigation.

window.WordTinderDeck = (function () {
    const SCORE_DAYS = { 1: 1, 2: 2, 3: 3, 4: 4, 5: 5, 6: 6, 7: 7, 8: 10, 9: 14, 10: 21 };

    let deck = [];
    let index = 0;
    let totalCount = 0;
    let flashcardMode = false;
    let revealedIds = new Set();
    let inlineReviewOpen = false;
    let isAnimating = false;
    let callbacks = {};

    // Drag state
    let pointerId = null;
    let startX = 0;
    let startY = 0;
    let lastX = 0;
    let startTime = 0;
    let dragMode = null; // null | 'horizontal' | 'vertical'

    function escapeHtml(text) {
        return String(text ?? '')
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;');
    }

    function init(opts) {
        callbacks = opts || {};
        bindControls();
    }

    function reset(items, total) {
        deck = Array.isArray(items) ? [...items] : [];
        totalCount = typeof total === 'number' ? total : deck.length;
        index = 0;
        revealedIds.clear();
        inlineReviewOpen = !!(callbacks.isDueOnly && callbacks.isDueOnly());
        render();
    }

    function appendItems(items, total) {
        if (Array.isArray(items) && items.length) {
            const existingIds = new Set(deck.map(w => w.id));
            items.forEach(w => {
                if (!existingIds.has(w.id)) deck.push(w);
            });
        }
        if (typeof total === 'number') totalCount = total;
        updateCounterAndButtons();
        renderBehindCardsOnly();
    }

    function removeCurrentAndAdvance() {
        if (!deck.length) return;
        deck.splice(index, 1);
        totalCount = Math.max(0, totalCount - 1);
        if (index >= deck.length) {
            index = Math.max(0, deck.length - 1);
        }
        checkLoadMore();
        render();
    }

    function updateWordInDeck(updatedWord) {
        const idx = deck.findIndex(w => w.id === updatedWord.id);
        if (idx >= 0) {
            deck[idx] = { ...deck[idx], ...updatedWord };
            render();
        }
    }

    function getCurrentWord() {
        return deck[index] || null;
    }

    function shuffleDeck() {
        if (deck.length <= 1) return;
        for (let i = deck.length - 1; i > 0; i--) {
            const j = Math.floor(Math.random() * (i + 1));
            [deck[i], deck[j]] = [deck[j], deck[i]];
        }
        index = 0;
        revealedIds.clear();
        render();
    }

    function checkLoadMore() {
        if (callbacks.onNeedMore && deck.length - index <= 5) {
            callbacks.onNeedMore();
        }
    }

    function goNext(fromSwipe) {
        if (isAnimating || !deck.length) return;
        if (index >= deck.length - 1) {
            bounceEdge('end');
            return;
        }
        isAnimating = true;
        const activeCard = document.querySelector('#tinder-stage .tinder-card-active');
        if (activeCard) {
            activeCard.style.transition = 'transform 0.28s cubic-bezier(0.22, 1, 0.36, 1), opacity 0.25s ease';
            activeCard.style.transform = 'translateX(-125%) rotate(-16deg)';
            activeCard.style.opacity = '0';
        }
        setTimeout(() => {
            index++;
            isAnimating = false;
            checkLoadMore();
            render();
        }, fromSwipe ? 230 : 250);
    }

    function goPrev(fromSwipe) {
        if (isAnimating || !deck.length) return;
        if (index <= 0) {
            bounceEdge('start');
            return;
        }
        isAnimating = true;
        index--;
        render(true);
        const newTop = document.querySelector('#tinder-stage .tinder-card-active');
        if (newTop) {
            newTop.style.transition = 'none';
            newTop.style.transform = 'translateX(-110%) rotate(-12deg)';
            newTop.style.opacity = '0.2';
            // Force reflow
            void newTop.offsetWidth;
            newTop.style.transition = 'transform 0.3s cubic-bezier(0.22, 1, 0.36, 1), opacity 0.25s ease';
            newTop.style.transform = 'translateX(0) rotate(0deg)';
            newTop.style.opacity = '1';
        }
        setTimeout(() => {
            isAnimating = false;
        }, 300);
    }

    function bounceEdge(which) {
        const activeCard = document.querySelector('#tinder-stage .tinder-card-active');
        if (activeCard) {
            activeCard.style.transition = 'transform 0.28s cubic-bezier(0.34, 1.56, 0.64, 1)';
            activeCard.style.transform = 'translateX(0) rotate(0deg)';
            const stamps = activeCard.querySelectorAll('.tinder-stamp');
            stamps.forEach(s => s.style.opacity = '0');
        }
        const $hint = $('#tinder-edge-toast');
        $hint.text(which === 'start' ? 'İlk karttasınız' : 'Son karttasınız — başa dönmek için sağa kaydırın veya yenileyin')
            .addClass('show');
        clearTimeout(bounceEdge._t);
        bounceEdge._t = setTimeout(() => $hint.removeClass('show'), 1800);
    }

    function buildCardHtml(w, isTop) {
        const safeWord = escapeHtml(w.word);
        const badges = (callbacks.renderFormBadges ? callbacks.renderFormBadges(w.forms) : '');
        const ukBtn = w.ukMp3 ? `<button type="button" class="btn-audio" onclick="playWordAudio(this, '${escapeHtml(w.ukMp3)}')" title="İngiliz Telaffuzu"><i class="bi bi-volume-up"></i> UK</button>` : '';
        const usBtn = w.usMp3 ? `<button type="button" class="btn-audio" onclick="playWordAudio(this, '${escapeHtml(w.usMp3)}')" title="Amerikan Telaffuzu"><i class="bi bi-volume-up"></i> US</button>` : '';

        let statusPill = '';
        if (w.isLearned) {
            if (w.isDue) {
                statusPill = '<span class="tinder-status-pill due"><i class="bi bi-alarm-fill"></i> Tekrarı Geldi</span>';
            } else if (w.nextReviewDate) {
                statusPill = `<span class="tinder-status-pill learned"><i class="bi bi-check-circle-fill"></i> Tekrar: ${escapeHtml(w.nextReviewDate)}</span>`;
            } else {
                statusPill = '<span class="tinder-status-pill learned"><i class="bi bi-check-circle-fill"></i> Öğrenildi</span>';
            }
        } else {
            statusPill = '<span class="tinder-status-pill unlearned"><i class="bi bi-hourglass-split"></i> Öğrenilmedi</span>';
        }

        const notesRendered = w.notes && String(w.notes).trim()
            ? renderWordNotes(w.notes)
            : '<div class="tinder-empty-note"><i class="bi bi-journal-x fs-2 opacity-50"></i><p class="mt-2 mb-0">Bu kelime için henüz not eklenmemiş.</p><small>Aşağıdaki "AI Not" butonuyla hemen oluşturabilirsiniz.</small></div>';

        const isHidden = flashcardMode && !revealedIds.has(w.id);

        // Inline SRS review strip for learned words with review enabled
        let inlineReviewHtml = '';
        if (isTop && w.isLearned && w.nextReviewDate) {
            const scoreButtons = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10].map(s =>
                `<button type="button" class="tinder-score-btn" data-word-id="${w.id}" data-score="${s}">
                    <span>${s}</span><small>${SCORE_DAYS[s]}g</small>
                </button>`
            ).join('');

            inlineReviewHtml = `
                <div class="tinder-review-drawer ${inlineReviewOpen ? 'open' : ''}" id="tinder-review-drawer">
                    <div class="d-flex justify-content-between align-items-center mb-2">
                        <span class="small fw-600 text-warning"><i class="bi bi-lightning-charge-fill"></i> Hızlı Tekrar Puanla (1-10)</span>
                        <button type="button" class="btn btn-link btn-sm text-muted p-0 text-decoration-none tinder-toggle-review-drawer">
                            ${inlineReviewOpen ? 'Gizle' : 'Aç'}
                        </button>
                    </div>
                    <div class="tinder-score-grid">${scoreButtons}</div>
                    <form class="tinder-custom-days-form mt-2 d-flex gap-2" data-word-id="${w.id}">
                        <input type="number" min="1" max="3650" step="1" required class="form-control filter-control form-control-sm" placeholder="Özel gün (1-3650)" />
                        <button type="submit" class="btn-indigo btn-sm-custom py-1 px-3">Kaydet</button>
                    </form>
                </div>`;
        }

        let primaryAction = '';
        if (!w.isLearned) {
            primaryAction = `<button type="button" class="btn btn-success btn-sm-custom py-1 px-3 mark-learned-btn" data-id="${w.id}" data-word="${safeWord}"><i class="bi bi-check-lg"></i> Öğrendim</button>`;
        } else if (w.nextReviewDate) {
            primaryAction = `<button type="button" class="btn-indigo btn-sm-custom py-1 px-3 tinder-toggle-review-drawer"><i class="bi bi-arrow-repeat"></i> ${inlineReviewOpen ? 'Puanı Gizle' : 'Tekrar Puanla'}</button>`;
        } else {
            primaryAction = `<button type="button" class="btn btn-secondary-custom btn-sm-custom py-1 px-2 toggle-review-btn" data-id="${w.id}"><i class="bi bi-arrow-repeat"></i> Tekrarı Aç</button>`;
        }

        return `
            <div class="tinder-stamp tinder-stamp-next">SONRAKİ <i class="bi bi-arrow-right"></i></div>
            <div class="tinder-stamp tinder-stamp-prev"><i class="bi bi-arrow-left"></i> ÖNCEKİ</div>

            <div class="tinder-card-header">
                <div class="min-w-0">
                    <div class="d-flex align-items-center gap-2 flex-wrap mb-1">
                        ${statusPill}
                    </div>
                    <h2 class="tinder-word-title">${safeWord}</h2>
                    <div class="badges-area mt-1">${badges}</div>
                </div>
                <div class="audio-controls flex-shrink-0">${ukBtn}${usBtn}</div>
            </div>

            <div class="tinder-card-body-wrap">
                <div class="tinder-card-body word-notes-md ${isHidden ? 'is-blurred' : ''}">
                    ${notesRendered}
                </div>
                ${isHidden ? `
                    <div class="tinder-reveal-overlay">
                        <button type="button" class="btn-indigo px-4 py-2 tinder-reveal-btn" data-id="${w.id}">
                            <i class="bi bi-eye-fill me-1"></i> Anlamı ve Notları Göster
                        </button>
                    </div>` : ''}
            </div>

            ${inlineReviewHtml}

            <div class="tinder-card-footer">
                <div class="d-flex flex-wrap align-items-center gap-2">
                    ${primaryAction}
                    <button type="button" class="btn btn-secondary-custom btn-sm-custom py-1 px-2 tinder-ai-gen-btn" data-id="${w.id}" data-word="${safeWord}" title="DeepSeek AI ile bu kelimenin notunu üret">
                        <i class="bi bi-cpu-fill text-primary"></i> AI Not
                    </button>
                    <button type="button" class="btn btn-secondary-custom btn-sm-custom py-1 px-2 open-grammar-modal"
                        data-word="${safeWord}" data-uk="${escapeHtml(w.ukMp3 || '')}" data-us="${escapeHtml(w.usMp3 || '')}" title="Sözlük & Örnekler">
                        <i class="bi bi-stars text-info"></i>
                    </button>
                </div>
                <div class="d-flex align-items-center gap-1">
                    <a href="/Words/Details/${w.id}" class="btn btn-secondary-custom btn-sm-custom p-1 px-2" title="Detaylar"><i class="bi bi-eye"></i></a>
                    <a href="/Words/Edit/${w.id}" class="btn btn-secondary-custom btn-sm-custom p-1 px-2" title="Düzenle"><i class="bi bi-pencil"></i></a>
                </div>
            </div>`;
    }

    function updateCounterAndButtons() {
        const total = Math.max(totalCount, deck.length);
        const currentNum = deck.length ? index + 1 : 0;
        $('#tinder-counter').text(`${currentNum} / ${total}`);
        const pct = total > 0 ? Math.round((currentNum / total) * 100) : 0;
        $('#tinder-progress-fill').css('width', pct + '%');
        $('#btn-tinder-prev').prop('disabled', index <= 0 || deck.length === 0);
        $('#btn-tinder-next').prop('disabled', index >= deck.length - 1 || deck.length === 0);

        const isDue = callbacks.isDueOnly && callbacks.isDueOnly();
        $('#tinder-due-indicator').toggle(!!isDue);
    }

    function renderBehindCardsOnly() {
        const stage = document.getElementById('tinder-stage');
        if (!stage || !deck.length) return;
        stage.querySelectorAll('.tinder-card-behind-1, .tinder-card-behind-2').forEach(el => el.remove());

        if (deck[index + 2]) {
            const c2 = document.createElement('div');
            c2.className = 'tinder-card tinder-card-behind-2';
            c2.innerHTML = `<div class="tinder-card-header"><h2 class="tinder-word-title opacity-50">${escapeHtml(deck[index + 2].word)}</h2></div>`;
            stage.prepend(c2);
        }
        if (deck[index + 1]) {
            const c1 = document.createElement('div');
            c1.className = 'tinder-card tinder-card-behind-1';
            c1.innerHTML = `<div class="tinder-card-header"><h2 class="tinder-word-title opacity-75">${escapeHtml(deck[index + 1].word)}</h2></div>`;
            stage.prepend(c1);
        }
    }

    function render(skipAttach) {
        const stage = document.getElementById('tinder-stage');
        if (!stage) return;

        updateCounterAndButtons();

        if (!deck.length) {
            stage.innerHTML = `
                <div class="tinder-empty-state">
                    <i class="bi bi-layers fs-1 text-muted"></i>
                    <h4 class="mt-3">Gösterilecek Kart Kalmadı</h4>
                    <p class="text-muted small mb-0">Filtrelerinizi değiştirebilir veya yeni kelime ekleyebilirsiniz.</p>
                </div>`;
            return;
        }

        const current = deck[index];
        let html = '';

        if (deck[index + 2]) {
            html += `<div class="tinder-card tinder-card-behind-2"><div class="tinder-card-header"><h2 class="tinder-word-title opacity-50">${escapeHtml(deck[index + 2].word)}</h2></div></div>`;
        }
        if (deck[index + 1]) {
            html += `<div class="tinder-card tinder-card-behind-1"><div class="tinder-card-header"><h2 class="tinder-word-title opacity-75">${escapeHtml(deck[index + 1].word)}</h2></div></div>`;
        }

        html += `<div class="tinder-card tinder-card-active" id="tinder-active-card">${buildCardHtml(current, true)}</div>`;
        stage.innerHTML = html;

        const topCard = document.getElementById('tinder-active-card');
        if (topCard && !skipAttach) {
            attachSwipeHandlers(topCard);
        } else if (topCard) {
            attachSwipeHandlers(topCard);
        }
    }

    function attachSwipeHandlers(card) {
        card.addEventListener('pointerdown', function (e) {
            if (isAnimating) return;
            // Ignore gestures started on interactive buttons/inputs/links
            if (e.target.closest('button, a, input, select, textarea, label')) return;

            pointerId = e.pointerId;
            startX = e.clientX;
            startY = e.clientY;
            lastX = e.clientX;
            startTime = Date.now();
            dragMode = null;
            card.style.transition = 'none';
        });

        card.addEventListener('pointermove', function (e) {
            if (pointerId !== e.pointerId || isAnimating) return;

            const dx = e.clientX - startX;
            const dy = e.clientY - startY;
            lastX = e.clientX;

            if (!dragMode) {
                if (Math.abs(dx) < 8 && Math.abs(dy) < 8) return;
                if (Math.abs(dx) > Math.abs(dy) * 1.15) {
                    dragMode = 'horizontal';
                    try { card.setPointerCapture(e.pointerId); } catch (_) { }
                    card.classList.add('is-dragging');
                } else {
                    dragMode = 'vertical';
                    return;
                }
            }

            if (dragMode !== 'horizontal') return;

            e.preventDefault();

            // Resistance at deck boundaries
            let effectiveDx = dx;
            if ((dx > 0 && index === 0) || (dx < 0 && index >= deck.length - 1)) {
                effectiveDx = dx * 0.35;
            }

            const rotate = effectiveDx * 0.045;
            card.style.transform = `translate3d(${effectiveDx}px, ${Math.abs(effectiveDx) * 0.04}px, 0) rotate(${rotate}deg)`;

            const ratio = Math.min(1, Math.abs(dx) / 100);
            const nextStamp = card.querySelector('.tinder-stamp-next');
            const prevStamp = card.querySelector('.tinder-stamp-prev');
            if (nextStamp) nextStamp.style.opacity = dx < -15 ? String(ratio) : '0';
            if (prevStamp) prevStamp.style.opacity = dx > 15 && index > 0 ? String(ratio) : '0';

            // Gently lift behind card as user drags left
            const behind1 = document.querySelector('#tinder-stage .tinder-card-behind-1');
            if (behind1 && dx < 0) {
                const scale = 0.95 + (0.05 * ratio);
                const ty = 10 * (1 - ratio);
                behind1.style.transform = `translateY(${ty}px) scale(${scale})`;
            }
        }, { passive: false });

        function endDrag(e) {
            if (pointerId !== e.pointerId) return;
            const wasHorizontal = dragMode === 'horizontal';
            pointerId = null;
            dragMode = null;
            card.classList.remove('is-dragging');

            if (!wasHorizontal) return;

            const dx = lastX - startX;
            const elapsed = Math.max(1, Date.now() - startTime);
            const velocity = Math.abs(dx) / elapsed; // px per ms
            const triggered = Math.abs(dx) > 85 || (velocity > 0.55 && Math.abs(dx) > 35);

            const behind1 = document.querySelector('#tinder-stage .tinder-card-behind-1');
            if (behind1) behind1.style.transform = '';

            if (triggered && dx < 0) {
                // Swipe Left -> Next
                if (index < deck.length - 1) {
                    goNext(true);
                } else {
                    bounceEdge('end');
                }
            } else if (triggered && dx > 0) {
                // Swipe Right -> Previous
                if (index > 0) {
                    goPrev(true);
                } else {
                    bounceEdge('start');
                }
            } else {
                // Snap back
                card.style.transition = 'transform 0.3s cubic-bezier(0.34, 1.56, 0.64, 1)';
                card.style.transform = 'translate3d(0, 0, 0) rotate(0deg)';
                const stamps = card.querySelectorAll('.tinder-stamp');
                stamps.forEach(s => s.style.opacity = '0');
            }
        }

        card.addEventListener('pointerup', endDrag);
        card.addEventListener('pointercancel', endDrag);
    }

    function bindControls() {
        $('#btn-tinder-next').off('click').on('click', () => goNext(false));
        $('#btn-tinder-prev').off('click').on('click', () => goPrev(false));
        $('#btn-tinder-shuffle').off('click').on('click', shuffleDeck);

        $('#tinder-flashcard-toggle').off('change').on('change', function () {
            flashcardMode = $(this).is(':checked');
            revealedIds.clear();
            render();
        });

        $(document).on('click', '.tinder-reveal-btn', function () {
            const id = $(this).data('id');
            revealedIds.add(id);
            render();
        });

        $(document).on('click', '.tinder-toggle-review-drawer', function () {
            inlineReviewOpen = !inlineReviewOpen;
            render();
        });

        // Inline SRS review score submission
        $(document).on('click', '.tinder-score-btn', function () {
            const wordId = $(this).data('word-id');
            const score = $(this).data('score');
            submitInlineReview(wordId, { score }, $(this));
        });

        $(document).on('submit', '.tinder-custom-days-form', function (e) {
            e.preventDefault();
            const wordId = $(this).data('word-id');
            const days = Number($(this).find('input').val());
            if (!days || days < 1) return;
            submitInlineReview(wordId, { days }, $(this).find('button'));
        });

        // Single-word AI note generation directly from Tinder card
        $(document).on('click', '.tinder-ai-gen-btn', function () {
            const wordId = $(this).data('id');
            const wordName = $(this).data('word');
            const current = deck.find(w => w.id === wordId);
            if (current && current.notes && current.notes.trim()) {
                if (!confirm(`"${wordName}" kelimesinin mevcut notunun üzerine AI ile yeni not yazılsın mı?`)) return;
            }
            const $btn = $(this).prop('disabled', true);
            const orig = $btn.html();
            $btn.html('<span class="spinner-border spinner-border-sm"></span>');

            $.post('/Ai/GenerateSingleWordNote', { wordId, saveToWord: true }, function (res) {
                if (res.success) {
                    updateWordInDeck({ id: wordId, notes: res.notes });
                } else {
                    alert(res.message || 'AI notu oluşturulamadı.');
                }
            }).fail(() => alert('AI isteği başarısız oldu.'))
              .always(() => $btn.prop('disabled', false).html(orig));
        });

        // Desktop keyboard support when Tinder view is visible
        $(document).on('keydown', function (e) {
            if (!$('#tinder-deck-section').is(':visible')) return;
            if ($(e.target).is('input, textarea, select')) return;
            if ($('.modal.show').length) return;

            if (e.key === 'ArrowRight') {
                e.preventDefault();
                goNext(false);
            } else if (e.key === 'ArrowLeft') {
                e.preventDefault();
                goPrev(false);
            } else if (e.key === ' ' && flashcardMode) {
                const cur = getCurrentWord();
                if (cur && !revealedIds.has(cur.id)) {
                    e.preventDefault();
                    revealedIds.add(cur.id);
                    render();
                }
            }
        });
    }

    function submitInlineReview(wordId, payload, $triggerBtn) {
        $('.tinder-score-btn, .tinder-custom-days-form button').prop('disabled', true);
        $.post('/Words/SubmitReview', { id: wordId, ...payload }, function (res) {
            if (res.success) {
                if (callbacks.onStatsChanged) callbacks.onStatsChanged();
                const isDue = callbacks.isDueOnly && callbacks.isDueOnly();
                if (isDue) {
                    // Remove completed due card and glide to next
                    removeCurrentAndAdvance();
                } else {
                    updateWordInDeck({
                        id: wordId,
                        nextReviewDate: res.nextReviewDate,
                        intervalDays: res.intervalDays,
                        isDue: false
                    });
                    if (index < deck.length - 1) goNext(false);
                }
            } else {
                alert(res.message || 'Tekrar kaydedilemedi.');
            }
        }).fail(() => alert('Tekrar kaydedilemedi.'))
          .always(() => $('.tinder-score-btn, .tinder-custom-days-form button').prop('disabled', false));
    }

    return {
        init,
        reset,
        appendItems,
        removeCurrentAndAdvance,
        updateWordInDeck,
        getCurrentWord,
        goNext,
        goPrev
    };
})();
