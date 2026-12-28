// 批號追溯摘要（lot-traceability-a1.md F4 第二步、§10.9）。
// 掃箱號或輸入批號 → GET /api/mobile/inv/lot-trace：反向一層（工單來源連同它的投入批）＋召回範圍五區的筆數。
// 只讀、一律要連線（斷線保護只管送出）；明細到桌機「批號追溯」看。
    let scanner    = null;
    let scanModal  = null;
    let cameraOpen = false;
    let uomDecimals = {};

    // 節點種類／關係 → 字典鍵。寫成字面，MobileI18nKeyTests 才掃得到「用到的鍵都存在」。
    const KIND_KEYS = {
        Supplier:   'lottrace.kind_supplier',
        Customer:   'lottrace.kind_customer',
        WorkOrder:  'lottrace.kind_work_order',
        Lot:        'lottrace.kind_lot',
        OtherPlant: 'lottrace.kind_other_plant',
    };
    const RELATION_KEYS = {
        PartnerInflow:   'lottrace.rel_partner_inflow',
        WorkOrderOutput: 'lottrace.rel_wo_output',
        LotChange:       'lottrace.rel_lot_change',
        CrossPlant:      'lottrace.rel_cross_plant',
    };
    const KIND_ICONS = {
        Supplier: 'bi-truck', Customer: 'bi-person-badge', WorkOrder: 'bi-gear',
        Lot: 'bi-box', OtherPlant: 'bi-building-lock',
    };

    (async () => {
        const user = await requireAuth();
        if (!user) return;

        uomDecimals = await getUomDecimalsMap();

        scanModal = new bootstrap.Modal(document.getElementById('scannerModal'));
        scanner = new BarcodeScanner({
            onScan: async code => {
                document.getElementById('codeInput').value = code;
                if (cameraOpen) { scanner.stopCamera(); cameraOpen = false; }
                scanModal.hide();
                await queryTrace();
            }
        });

        document.getElementById('codeInput').addEventListener('keydown', e => {
            if (e.key === 'Enter') queryTrace();
        });

        // 從其他頁帶 ?code= 進來（例如日後由庫存查詢連過來）直接查
        const preset = new URLSearchParams(location.search).get('code');
        if (preset) {
            document.getElementById('codeInput').value = preset;
            await queryTrace();
        }
    })();

    function openScanner() {
        scanModal.show();
        scanner.startCamera('scanModalReader');
        cameraOpen = true;
    }

    document.getElementById('scannerModal').addEventListener('hidden.bs.modal', () => {
        scanner.stopCamera();
        cameraOpen = false;
    });

    function hideAll() {
        document.getElementById('resultSection').classList.add('u-display-none');
        document.getElementById('candidateSection').classList.add('u-display-none');
    }

    async function queryTrace(productCode) {
        const code = document.getElementById('codeInput').value.trim();
        if (!code) { showToast(t('lottrace.err_code'), 'warning'); return; }
        hideAll();

        let url = `/api/mobile/inv/lot-trace?code=${encodeURIComponent(code)}`;
        if (typeof productCode === 'string' && productCode) url += `&productCode=${encodeURIComponent(productCode)}`;
        const res = await apiGet(url);
        const data = res?.data;
        if (!data) return;   // 403／404／斷線：api.js 已提示

        if (data.candidates) { renderCandidates(data); return; }
        render(data);
    }

    function renderCandidates(data) {
        const rows = document.getElementById('candidateRows');
        rows.innerHTML = data.candidates.map(c => `
            <button type="button" class="list-group-item list-group-item-action py-2" data-product="${escHtml(c.productCode)}">
                <div class="fw-semibold">${escHtml(c.productCode)}</div>
                <div class="small text-muted">${escHtml(c.productName)}</div>
            </button>`).join('');
        rows.querySelectorAll('[data-product]').forEach(b =>
            b.addEventListener('click', () => queryTrace(b.dataset.product)));
        document.getElementById('candidateMore').classList.toggle('u-display-none', !data.more);
        document.getElementById('candidateSection').classList.remove('u-display-none');
    }

    function qty(v, uom) {
        return `${formatQty(v, uom, uomDecimals)} ${escHtml(uom || '')}`.trim();
    }

    function render(d) {
        const s = d.start;
        document.getElementById('startProduct').textContent = s.productCode;
        document.getElementById('startName').textContent    = s.productName || '';
        document.getElementById('startLot').textContent     = s.lotNo;
        document.getElementById('startPlant').textContent   = s.plantId;
        document.getElementById('startBox').textContent     = s.containerId || '';
        document.getElementById('startBoxBadge').classList.toggle('u-display-none', !s.containerId);
        const sup = (s.supplierLots || []).join(', ');
        document.getElementById('startSup').textContent = sup;
        document.getElementById('startSupBadge').classList.toggle('u-display-none', !sup);

        document.getElementById('sourceRows').innerHTML = d.sources.length
            ? d.sources.map(x => sourceRow(x, s.uom)).join('')
            : `<div class="text-muted small py-2">${t('lottrace.no_sources')}</div>`;

        const notes = [];
        if (d.unlinkedInQty > 0)       notes.push(tf('lottrace.unlinked_in', qty(d.unlinkedInQty, s.uom)));
        if (d.beforeTraceStartQty > 0) notes.push(tf('lottrace.before_start', qty(d.beforeTraceStartQty, s.uom)));
        const note = document.getElementById('unknownNote');
        note.innerHTML = notes.map(n => `<div><i class="bi bi-info-circle me-1"></i>${escHtml(n)}</div>`).join('');
        note.classList.toggle('u-display-none', notes.length === 0);

        const r = d.recall;
        document.getElementById('rcCustomers').textContent   = r.customers;
        document.getElementById('rcDocs').textContent        = tf('lottrace.rc_docs', r.shipmentDocs);
        document.getElementById('rcInStock').textContent     = r.inStockLocations;
        document.getElementById('rcInStockLots').textContent = tf('lottrace.rc_lots', r.inStockLots);
        document.getElementById('rcInProcess').textContent   = r.inProcessWorkOrders;
        document.getElementById('rcDeparted').textContent    = r.departed;
        document.getElementById('rcOther').textContent       = r.other;
        document.getElementById('truncatedNote').classList.toggle('u-display-none', !d.forwardTruncated);

        document.getElementById('desktopBackward').href = d.desktopBackwardUrl;
        document.getElementById('desktopForward').href  = d.desktopForwardUrl;
        document.getElementById('resultSection').classList.remove('u-display-none');
    }

    function sourceRow(x, startUom) {
        const kind = t(KIND_KEYS[x.kind] || 'lottrace.kind_lot');
        const rel  = RELATION_KEYS[x.relation] ? t(RELATION_KEYS[x.relation]) : '';
        let title;
        switch (x.kind) {
            case 'Supplier':
            case 'Customer':  title = `${escHtml(x.partnerCode)} ${escHtml(x.partnerName)}`; break;
            case 'WorkOrder': title = escHtml(x.workOrderId); break;
            case 'OtherPlant': title = `${escHtml(x.productCode)} ${escHtml(x.productName)}`; break;
            default:          title = `${escHtml(x.productCode)} ${escHtml(x.productName)} · ${t('lottrace.lot')} ${escHtml(x.lotNo)}${x.plantId ? ` (${escHtml(x.plantId)})` : ''}`;
        }
        // 完工入庫的單號就是工單號，標題已經顯示過了，不再重複列一次。
        const docNos = (x.docNos || []).filter(d => d !== x.workOrderId);
        const docs = docNos.length
            ? `<div class="text-muted u-font-size-p75rem">${escHtml(docNos.join(', '))}</div>` : '';
        const inputs = (x.inputs || []).length
            ? `<div class="mt-1 ps-3 border-start">
                 <div class="text-muted u-font-size-p75rem">${t('lottrace.wo_inputs')}</div>
                 ${x.inputs.map(i => `
                   <div class="d-flex justify-content-between small py-1">
                     <div>${escHtml(i.productCode)} <span class="text-muted">${escHtml(i.productName)}</span>
                       ${i.kind === 'OtherPlant'
                           ? `<span class="badge bg-secondary">${t('lottrace.kind_other_plant')}</span>`
                           : i.notLotControlled
                               ? `<span class="badge bg-light text-dark border">${t('lottrace.not_lot_controlled')}</span>`
                               : `<span class="badge bg-light text-dark border">${t('lottrace.lot')} ${escHtml(i.lotNo)}</span>`}
                     </div>
                     <div class="text-nowrap ms-2">${qty(i.qty, i.uom)}</div>
                   </div>`).join('')}
               </div>` : '';
        return `
            <div class="py-2 border-bottom">
                <div class="d-flex justify-content-between align-items-start">
                    <div>
                        <div class="small text-muted"><i class="bi ${KIND_ICONS[x.kind] || 'bi-box'} me-1"></i>${kind}${rel ? ` · ${rel}` : ''}</div>
                        <div class="fw-semibold">${title}</div>
                        ${docs}
                    </div>
                    <div class="fw-bold text-nowrap ms-2">${qty(x.qty, startUom)}</div>
                </div>
                ${inputs}
            </div>`;
    }
