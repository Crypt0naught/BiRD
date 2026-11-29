(() => {
    let visible = false;
    let view = {state:'choose', targets:[]};
    let directAddress = '';

    function show() {
        if (app.role !== 'Admin') return;
        PhoneBirdEye.closeMenu();
        overlay.innerHTML = `<div class="modal-shade">
            <section class="modal" id="tv-install-panel" role="dialog" aria-label="Install on Android TV" data-app-dialog>
                <div class="row spread"><h3>Install on Android TV</h3>${button('x', 'Close TV installation', 'dismiss')}</div>
                <div class="tv-install-content"></div><p class="small" role="status"></p>
            </section>
        </div>`;
        visible = true;
        view = {state:'choose', targets:[]};
        directAddress = '';
        render(true);
        send('tv-install-state');
    }

    function render(rebuild) {
        const panel = document.getElementById('tv-install-panel');
        if (!panel) return;
        const content = panel.querySelector('.tv-install-content');
        const status = panel.querySelector('[role=status]');
        if (view.state === 'choose') {
            const rows = (view.targets || []).map(target => '<button class="secondary" type="button" data-tv-install-target="' +
                escapeText(target.id) + '">' + escapeText(target.name) + ' · ' + escapeText(target.address) + '</button>');
            if (!content.querySelector('#tv-install-direct')) {
                content.innerHTML = '<p>Keep the phone and TV on the same network.</p>' +
                    '<div class="form" data-tv-install-targets></div>' +
                    '<form id="tv-install-direct" autocomplete="off">' +
                    '<p>If your TV isn’t listed, enter its IP address and choose the debugging option enabled on the TV.</p>' +
                    '<label class="field">TV IP address<input name="address" type="text" required maxlength="80" ' +
                    'autocapitalize="off" spellcheck="false" placeholder="192.168.1.50"></label>' +
                    '<div class="row"><button type="submit" class="secondary" value="wireless">Find TV with Wireless debugging</button>' +
                    '<button type="submit" class="primary" value="direct">Install using USB debugging</button></div></form>';
                content.querySelector('#tv-install-direct').elements.namedItem('address').value = directAddress;
            }
            content.querySelector('[data-tv-install-targets]').innerHTML = rows.join('');
            status.textContent = view.message || (rows.length ? '' : 'Looking for TVs with Wireless debugging…');
            return;
        }
        if (view.state === 'ready' || view.state === 'failed' && view.remembered) {
            content.innerHTML = '<p>' + escapeText(view.name) +
                '</p><div class="row"><button class="secondary" type="button" data-tv-install-back>Choose another device</button>' +
                '<button type="button" class="primary" data-tv-install-saved>Install update</button></div>';
            status.textContent = view.message || 'Paired with this phone.';
            return;
        }
        if (view.state === 'pair' || view.state === 'failed') {
            if (rebuild || !content.querySelector('form')) {
                content.innerHTML = '<p>' + escapeText(view.name) +
                    '</p><p>On that TV, open Wireless debugging and choose Pair device with pairing code.</p>' +
                    '<form id="tv-install-form" autocomplete="off"><label class="field">Pairing code' +
                    '<input name="code" type="password" inputmode="numeric" autocomplete="off" required pattern="[0-9]{6}" maxlength="6"></label>' +
                    '<div class="row"><button class="secondary" type="button" data-tv-install-back>Choose another device</button>' +
                    '<button type="submit" class="primary">Pair and install</button></div></form>';
            }
            content.querySelector('[type=submit]').disabled = !view.pairReady;
            status.textContent = view.message || (view.pairReady ? '' : 'Waiting for the TV’s pairing-code screen…');
            return;
        }
        content.innerHTML = view.state === 'installed'
            ? '<button type="button" class="secondary" data-tv-install-back>Install on another device</button>' : '';
        status.textContent = view.message || '';
    }

    function state(data) {
        if (!visible) return;
        const rebuild = view.state !== data.state || view.selected !== data.selected;
        view = data;
        if (data.state === 'installed') directAddress = '';
        render(rebuild);
    }

    document.addEventListener('click', event => {
        if (event.target.closest('[data-install-tv]')) show();
        const target = event.target.closest('[data-tv-install-target]');
        if (target) send('tv-install-select', {id:target.dataset.tvInstallTarget});
        if (event.target.closest('[data-tv-install-back]')) send('tv-install-select', {id:''});
        if (event.target.closest('[data-tv-install-saved]')) startInstall('');
    });
    document.addEventListener('submit', event => {
        const form = event.target;
        if (form.id === 'tv-install-direct') {
            event.preventDefault();
            if (view.state !== 'choose') return;
            directAddress = form.elements.namedItem('address').value.trim();
            if (!directAddress) return;
            if (event.submitter?.value === 'wireless') {
                send('tv-install-select-address', {address:directAddress});
                return;
            }
            state({...view,state:'installing',message:'Preparing installation…'});
            send('tv-install-direct', {address:directAddress});
            return;
        }
        if (form.id !== 'tv-install-form') return;
        event.preventDefault();
        if (!view.pairReady || !view.selected) return;
        const code = form.elements.namedItem('code');
        const value = code.value;
        code.value = '';
        startInstall(value);
    });
    function startInstall(code){
        if(!view.selected)return;
        const request={id:view.selected,code};
        state({...view,state:'installing',message:'Preparing installation…'});
        send('tv-install-start', request);
    }
    new MutationObserver(() => {
        if (visible && !document.getElementById('tv-install-panel')) {
            visible = false;
            send('tv-install-close');
        }
    }).observe(overlay, {childList:true});

    const previous = window.receive;
    window.receive = (type, data) => {
        if (type === 'tv-install') state(data);
        else previous(type, data);
    };
})();
