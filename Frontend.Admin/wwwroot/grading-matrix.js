// Табличный режим выставления задач (GradingMatrix):
// - верхний и нижний синхронизированные горизонтальные скроллбары;
// - crosshair-подсветка строки и колонки при наведении без перерисовок Blazor;
// - прямоугольное drag-выделение как в Excel (на 60fps через DOM-классы) + автоскролл у краёв;
// - ПКМ и Alt+клик по ячейке открывают историю/комментарий задачи;
// - Esc сбрасывает выделение, Ctrl+Z отменяет последний пакетный мазок.
window.gradingMatrix = (() => {
    const attached = new WeakMap();

    function bind(host, dotnet) {
        const topBar = host.querySelector('.fc-gm-hscroll');
        const topInner = topBar?.firstElementChild;
        const scrollBox = host.querySelector('.fc-gm-scroll');
        const table = host.querySelector('.fc-gm-table');
        if (!topBar || !topInner || !scrollBox || !table) return null;

        let hoverRow = null;
        let hoverCol = null;
        let dragging = false;
        let dragStart = null;
        let selectedCells = [];
        let velX = 0;
        let velY = 0;
        let rafId = null;

        const updateScrollbars = () => {
            const overflow = scrollBox.scrollWidth - scrollBox.clientWidth;
            topBar.hidden = overflow <= 1;
            scrollBox.classList.toggle('fc-gm-no-top-bar', overflow <= 1);
            topInner.style.width = `${topBar.clientWidth + Math.max(overflow, 0)}px`;
            if (Math.abs(topBar.scrollLeft - scrollBox.scrollLeft) > 1)
                topBar.scrollLeft = scrollBox.scrollLeft;
            scrollBox.classList.toggle('is-scrolled', scrollBox.scrollLeft > 2);
        };

        const onTopScroll = () => {
            if (Math.abs(scrollBox.scrollLeft - topBar.scrollLeft) > 1)
                scrollBox.scrollLeft = topBar.scrollLeft;
            scrollBox.classList.toggle('is-scrolled', scrollBox.scrollLeft > 2);
        };

        const onBoxScroll = () => {
            if (Math.abs(topBar.scrollLeft - scrollBox.scrollLeft) > 1)
                topBar.scrollLeft = scrollBox.scrollLeft;
            scrollBox.classList.toggle('is-scrolled', scrollBox.scrollLeft > 2);
        };

        const clearHover = () => {
            if (hoverRow) hoverRow.classList.remove('is-row-hover');
            if (hoverCol !== null) {
                table.querySelectorAll(`[data-cidx="${hoverCol}"]`).forEach(el => el.classList.remove('is-col-hover'));
            }
            hoverRow = null;
            hoverCol = null;
        };

        const onPointerOver = (e) => {
            const td = e.target?.closest?.('td.fc-gm-task-td');
            const tr = e.target?.closest?.('tr.fc-gm-student-row');
            if (tr !== hoverRow) {
                if (hoverRow) hoverRow.classList.remove('is-row-hover');
                hoverRow = tr || null;
                if (hoverRow) hoverRow.classList.add('is-row-hover');
            }
            const cIdx = td ? td.dataset.cidx : null;
            if (cIdx !== hoverCol) {
                if (hoverCol !== null) {
                    table.querySelectorAll(`[data-cidx="${hoverCol}"]`).forEach(el => el.classList.remove('is-col-hover'));
                }
                hoverCol = cIdx;
                if (hoverCol !== null) {
                    table.querySelectorAll(`[data-cidx="${hoverCol}"]`).forEach(el => el.classList.add('is-col-hover'));
                }
            }
        };

        const clearSelectionDom = () => {
            table.querySelectorAll('td.fc-gm-task-td.is-rect-selected')
                .forEach(el => el.classList.remove('is-rect-selected'));
            selectedCells = [];
        };

        const paintRect = (endR, endC) => {
            clearSelectionDom();
            const rMin = Math.min(dragStart.r, endR);
            const rMax = Math.max(dragStart.r, endR);
            const cMin = Math.min(dragStart.c, endC);
            const cMax = Math.max(dragStart.c, endC);
            const rows = table.querySelectorAll('tr.fc-gm-student-row');
            for (let i = 0; i < rows.length; i++) {
                const row = rows[i];
                const r = Number(row.dataset.ridx);
                if (r < rMin || r > rMax || row.dataset.restricted === '1') continue;
                const sid = row.dataset.sid;
                for (let c = cMin; c <= cMax; c++) {
                    const td = row.querySelector(`td.fc-gm-task-td[data-cidx="${c}"]`);
                    if (!td) continue;
                    td.classList.add('is-rect-selected');
                    selectedCells.push({ studentId: sid, taskId: Number(td.dataset.tid) });
                }
            }
        };

        const stepAutoScroll = () => {
            if (!dragging || (velX === 0 && velY === 0)) {
                rafId = null;
                return;
            }
            if (velX !== 0) {
                scrollBox.scrollLeft += velX;
                topBar.scrollLeft = scrollBox.scrollLeft;
                scrollBox.classList.toggle('is-scrolled', scrollBox.scrollLeft > 2);
            }
            if (velY !== 0) {
                scrollBox.scrollTop += velY;
            }
            rafId = requestAnimationFrame(stepAutoScroll);
        };

        const onPointerDown = (e) => {
            if (e.button !== 0) return;
            const td = e.target?.closest?.('td.fc-gm-task-td');
            if (!td) return;
            const row = td.closest('tr.fc-gm-student-row');
            if (!row || row.dataset.restricted === '1') return;

            if (e.altKey) {
                e.preventDefault();
                dotnet?.invokeMethodAsync('OnCellContextFromJs', row.dataset.sid, Number(td.dataset.tid));
                return;
            }

            e.preventDefault();
            dragging = true;
            dragStart = { r: Number(row.dataset.ridx), c: Number(td.dataset.cidx) };
            paintRect(dragStart.r, dragStart.c);
            host.classList.add('is-dragging');
        };

        const onPointerMove = (e) => {
            if (!dragging) return;
            const rect = scrollBox.getBoundingClientRect();
            const sticky = table.querySelector('th.fc-gm-col-prog');
            const stickyRight = sticky ? sticky.getBoundingClientRect().right : rect.left + 260;
            const edgeX = 48;
            const edgeY = 36;

            if (e.clientX > rect.right - edgeX) velX = 12;
            else if (e.clientX < stickyRight + edgeX && scrollBox.scrollLeft > 0) velX = -12;
            else velX = 0;

            if (e.clientY > rect.bottom - edgeY) velY = 10;
            else if (e.clientY < rect.top + 48 && scrollBox.scrollTop > 0) velY = -10;
            else velY = 0;

            if ((velX !== 0 || velY !== 0) && !rafId) {
                rafId = requestAnimationFrame(stepAutoScroll);
            }

            const el = document.elementFromPoint(e.clientX, e.clientY);
            const td = el?.closest?.('td.fc-gm-task-td');
            if (!td) return;
            const row = td.closest('tr.fc-gm-student-row');
            if (!row) return;
            paintRect(Number(row.dataset.ridx), Number(td.dataset.cidx));
        };

        const finishDrag = () => {
            if (!dragging) return;
            dragging = false;
            velX = 0;
            velY = 0;
            host.classList.remove('is-dragging');
            dotnet?.invokeMethodAsync('OnSelectionChangedFromJs', selectedCells);
        };

        const onContextMenu = (e) => {
            const td = e.target?.closest?.('td.fc-gm-task-td');
            if (!td) return;
            const row = td.closest('tr.fc-gm-student-row');
            if (!row || row.dataset.restricted === '1') return;
            e.preventDefault();
            dotnet?.invokeMethodAsync('OnCellContextFromJs', row.dataset.sid, Number(td.dataset.tid));
        };

        const onKeyDown = (e) => {
            const tag = document.activeElement?.tagName;
            if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return;
            if (e.key === 'Escape' && selectedCells.length > 0) {
                clearSelectionDom();
                dotnet?.invokeMethodAsync('OnClearSelectionFromJs');
            } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'z' && !e.shiftKey) {
                dotnet?.invokeMethodAsync('OnUndoShortcutFromJs');
            }
        };

        topBar.addEventListener('scroll', onTopScroll, { passive: true });
        scrollBox.addEventListener('scroll', onBoxScroll, { passive: true });
        table.addEventListener('pointerover', onPointerOver, { passive: true });
        table.addEventListener('pointerleave', clearHover);
        table.addEventListener('pointerdown', onPointerDown);
        table.addEventListener('contextmenu', onContextMenu);
        window.addEventListener('pointermove', onPointerMove);
        window.addEventListener('pointerup', finishDrag);
        window.addEventListener('pointercancel', finishDrag);
        window.addEventListener('keydown', onKeyDown);

        const observer = typeof ResizeObserver === 'function' ? new ResizeObserver(updateScrollbars) : null;
        observer?.observe(scrollBox);
        observer?.observe(table);
        updateScrollbars();

        return {
            table,
            update: updateScrollbars,
            setDotNet(next) { dotnet = next; },
            clearSelection: clearSelectionDom,
            dispose() {
                dragging = false;
                velX = 0;
                velY = 0;
                if (rafId) cancelAnimationFrame(rafId);
                topBar.removeEventListener('scroll', onTopScroll);
                scrollBox.removeEventListener('scroll', onBoxScroll);
                table.removeEventListener('pointerover', onPointerOver);
                table.removeEventListener('pointerleave', clearHover);
                table.removeEventListener('pointerdown', onPointerDown);
                table.removeEventListener('contextmenu', onContextMenu);
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', finishDrag);
                window.removeEventListener('pointercancel', finishDrag);
                window.removeEventListener('keydown', onKeyDown);
                observer?.disconnect();
            }
        };
    }

    return {
        attach(host, dotnet) {
            if (!host) return;
            const current = attached.get(host);
            if (current && current.table === host.querySelector('.fc-gm-table')) {
                current.setDotNet(dotnet);
                current.update();
                return;
            }
            current?.dispose();
            const binding = bind(host, dotnet);
            if (binding) attached.set(host, binding);
            else attached.delete(host);
        },
        clearSelection(host) {
            attached.get(host)?.clearSelection();
        },
        detach(host) {
            if (!host) return;
            attached.get(host)?.dispose();
            attached.delete(host);
        }
    };
})();
