// The Blazor select owns values and change validation. The floating list is
// short-lived so table scroll containers never clip it or retain roster data.
(() => {
    const root = document.documentElement;
    const narrow = matchMedia('(max-width: 960px)');
    let collapsed = null;
    window.monitorCanReleaseConsole = () => collapsed === null
        && !!document.querySelector('.page-dashboard[data-tray-idle=true]')
        && !document.querySelector('[role=dialog], .roster-menu, .resource-cell[aria-expanded=true], .rail-system[open]')
        && ![...document.querySelectorAll('.page-dashboard, .tc-scroll')].some(el => el.scrollTop || el.scrollLeft);
    function layout() {
        const small = collapsed ?? narrow.matches;
        root.classList.toggle('rail-small', small);
        const trigger = document.getElementById('rail-toggle');
        if (trigger) {
            trigger.setAttribute('aria-expanded', String(!small));
            trigger.title = small ? '展开侧栏' : '收起侧栏';
            trigger.setAttribute('aria-label', trigger.title);
        }
    }
    layout();
    narrow.addEventListener('change', layout);
    customElements.define('sentinel-rail', class extends HTMLElement {
        connectedCallback() { requestAnimationFrame(layout); }
    });
    document.addEventListener('click', e => {
        const next = e.target.closest('.task-seg > button');
        if (next && !matchMedia('(prefers-reduced-motion: reduce)').matches) {
            const previous = next.parentElement.querySelector('button:is(.is-on,[aria-pressed=true])');
            if (previous && previous !== next) {
                const from = previous.getBoundingClientRect();
                const to = next.getBoundingClientRect();
                next.style.setProperty('--slide-x', (from.left - to.left) + 'px');
                next.style.setProperty('--slide-scale', from.width / to.width);
            }
        }
        if (e.target.closest('#rail-toggle')) {
            collapsed = !root.classList.contains('rail-small');
            layout();
        }
        const info = document.querySelector('.rail-system[open]');
        if (info && !info.contains(e.target)) info.open = false;
    });
    document.addEventListener('keydown', e => {
        if (e.isComposing || e.defaultPrevented) return;
        if (e.key === 'Escape') {
            const info = document.querySelector('.rail-system[open]');
            if (info) info.open = false;
        }
        if (e.key !== '/' || e.ctrlKey || e.altKey || e.metaKey ||
            e.target.closest('input,textarea,select,[contenteditable=true]') ||
            document.querySelector('[aria-modal=true]')) return;
        const input = document.querySelector('.page input[type=search]');
        if (input) { e.preventDefault(); input.focus(); }
    });
    customElements.define('sentinel-process-detail', class extends HTMLElement {
        connectedCallback() {
            requestAnimationFrame(() => {
                if (this.isConnected) this.scrollIntoView({block:'nearest', inline:'nearest'});
            });
        }
    });
    let active;
    customElements.define('sentinel-picker', class extends HTMLElement {
        connectedCallback() {
            this.onclick = () => this.open();
            this.onkeydown = e => {
                if (['ArrowUp','ArrowDown'].includes(e.key)) {
                    e.preventDefault();
                    this.open();
                }
            };
        }
        disconnectedCallback() { this.close?.(); }
        open() {
            const select = this.querySelector('select'), trigger = this.querySelector('button');
            if (select.disabled) return;
            if (this.close) { this.close(); return; }
            active?.close();
            active = this;
            const menu = document.createElement('div');
            menu.className = 'roster-menu';
            const headerLabel = this.dataset.header || '';
            const headerMeta = this.dataset.meta || '';
            const clearLabel = this.dataset.clear || '';
            if (headerLabel) {
                const head = document.createElement('div');
                head.className = 'roster-head';
                const s = document.createElement('span');
                s.textContent = headerLabel;
                head.append(s);
                if (headerMeta) {
                    const sm = document.createElement('small');
                    sm.textContent = headerMeta;
                    sm.title = headerMeta;
                    head.append(sm);
                }
                menu.append(head);
            }
            const input = document.createElement('input');
            input.className = 'input';
            input.type = 'search';
            input.setAttribute('aria-label', '搜索成员');
            input.placeholder = '搜索成员';
            input.autocomplete = 'off';
            input.setAttribute('role', 'combobox');
            input.setAttribute('aria-expanded', 'true');
            input.setAttribute('aria-controls', 'roster-options');
            const list = document.createElement('div');
            list.id = 'roster-options';
            list.setAttribute('role', 'listbox');
            list.setAttribute('aria-label', '成员');
            menu.append(input, list);
            let clearBtn = null;
            if (clearLabel) {
                clearBtn = document.createElement('button');
                clearBtn.type = 'button';
                clearBtn.className = 'roster-clear';
                clearBtn.textContent = clearLabel;
                menu.append(clearBtn);
            }
            document.body.append(menu);
            trigger.setAttribute('aria-expanded', 'true');
            const abort = new AbortController(), events = {signal:abort.signal};
            this.close = (focus = true) => {
                abort.abort();
                this.close = active = null;
                trigger.setAttribute('aria-expanded','false');
                menu.remove();
                if (focus && trigger.isConnected) trigger.focus({preventScroll:true});
            };
            const rect = trigger.getBoundingClientRect();
            menu.style.width = Math.min(innerWidth - 16, Math.max(216,rect.width)) + 'px';
            menu.style.left = Math.max(8,Math.min(rect.left,innerWidth - menu.offsetWidth - 8)) + 'px';
            const above = rect.bottom + 285 > innerHeight && rect.top > innerHeight - rect.bottom;
            menu.style[above ? 'bottom':'top'] = (above ? innerHeight - rect.top : rect.bottom) + 5 + 'px';
            menu.style.maxHeight = (above ? rect.top : innerHeight - rect.bottom) - 12 + 'px';
            menu.style.transformOrigin = above ? 'bottom' : 'top';
            let index, matches;
            const highlight = i => {
                index = i;
                list.querySelector('.target')?.classList.remove('target');
                const option = list.children[i];
                if (!option) { input.removeAttribute('aria-activedescendant'); return; }
                input.setAttribute('aria-activedescendant',option.id);
                option.classList.add('target');
                option.scrollIntoView({block:'nearest'});
            };
            const skipPlaceholder = Boolean(headerLabel || clearLabel);
            input.oninput = () => {
                const term = input.value.trim().toLocaleLowerCase();
                matches = [...select.options].filter(o => (!skipPlaceholder || o.value !== '') && o.label.toLocaleLowerCase().includes(term));
                list.replaceChildren(...matches.map((o,i) => {
                    const row = document.createElement('div');
                    row.setAttribute('role','option');
                    row.setAttribute('aria-selected',String(o.selected && o.value !== ''));
                    row.id = 'roster-opt-' + i;
                    row.textContent = o.label;
                    row.onpointermove = () => { if (index !== i) highlight(i); };
                    row.onclick = () => choose(i);
                    return row;
                }));
                if (!matches.length) list.textContent = '没有匹配的成员';
                highlight(matches.length ? Math.max(0,matches.findIndex(o=>o.selected && o.value !== '')) : -1);
            };
            const choose = i => {
                if (i < 0) return;
                select.value = matches[i].value;
                this.close();
                select.dispatchEvent(new Event('change',{bubbles:true}));
            };
            if (clearBtn) {
                clearBtn.onclick = () => {
                    select.value = '';
                    this.close();
                    select.dispatchEvent(new Event('change',{bubbles:true}));
                };
            }
            input.onkeydown = e => {
                e.stopPropagation();
                if (e.isComposing) return;
                if (e.key === 'Tab') { this.close(); return; }
                if (!['Escape','Enter','ArrowDown','ArrowUp','Home','End'].includes(e.key)) return;
                e.preventDefault();
                if (e.key === 'Escape') this.close();
                else if (e.key === 'Enter') choose(index);
                else if (matches.length) highlight(e.key==='Home'?0:e.key==='End'?matches.length-1:
                    (index+matches.length+(e.key==='ArrowDown'?1:-1))%matches.length);
            };
            const outside = e => { if (!menu.contains(e.target) && !this.contains(e.target)) this.close(false); };
            document.addEventListener('pointerdown',outside,events);
            document.addEventListener('focusin',outside,events);
            window.addEventListener('resize',()=>this.close(false),events);
            document.addEventListener('scroll',e=>{if(!menu.contains(e.target)) this.close(false);},{...events,capture:true});
            input.focus({preventScroll:true});
            input.oninput();
        }
    });
})();

window.addEventListener('monitor-theme', () => {
    for (const button of document.querySelectorAll('[data-theme-choice]'))
        button.setAttribute('aria-pressed', String(button.dataset.themeChoice === document.documentElement.dataset.theme));
});
