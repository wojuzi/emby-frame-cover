define([], function () {
    'use strict';

    function FrameCoverController(view) {
        var $ = function (id) { return view.querySelector('#' + id); };

        var libs = [];
        var start = 0, limit = 60, total = 0;
        var current = null;          // 当前选中条目信息（/Info 返回的 data）
        var duration = 0;
        var lastSeconds = -1;        // 预览对应的秒数
        var rows = {};               // itemId -> 列表行里的封面 img
        var rowEls = {};             // itemId -> 列表行元素
        var searchTimer = null;
        var dragging = false;

        function status(msg, err) {
            var s = $('fcStatus');
            if (!s) return;
            s.textContent = msg || '';
            s.style.color = err ? '#e57373' : '#9ccc65';
        }
        function toast(m) { try { if (window.Dashboard && Dashboard.alert) Dashboard.alert(m); } catch (e) { } }
        function pad2(n) { n = Math.floor(n); return (n < 10 ? '0' : '') + n; }
        function fmt(sec) {
            if (!isFinite(sec) || sec < 0) sec = 0;
            var h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = Math.floor(sec % 60);
            return pad2(h) + ':' + pad2(m) + ':' + pad2(s);
        }
        function num(v, d) { var n = parseFloat(v); return isFinite(n) ? n : d; }

        function streamUrl(id) {
            return ApiClient.getUrl('Videos/' + id + '/stream', { static: 'true', api_key: ApiClient.accessToken() });
        }

        // ---------------- 媒体库与列表 ----------------

        function loadLibraries() {
            return ApiClient.getJSON(ApiClient.getUrl('FrameCover/Libraries')).then(function (r) {
                libs = (r && r.data) || [];
                var sel = $('fcLibrary');
                sel.innerHTML = '';
                libs.forEach(function (l) {
                    var o = document.createElement('option');
                    o.value = l.id;
                    o.textContent = l.name;
                    sel.appendChild(o);
                });
                if (libs.length) sel.selectedIndex = 0;
            });
        }

        function currentFilter() {
            var sel = $('fcFilter');
            return sel ? (sel.value || 'all') : 'all';
        }

        function loadItems(reset) {
            if (reset) start = 0;
            var f = currentFilter();
            var params = {
                LibraryId: parseInt($('fcLibrary').value, 10) || 0,
                Search: $('fcSearch').value || '',
                StartIndex: start,
                Limit: limit,
                OnlyStrm: f === 'strm',
                OnlyNoImage: f === 'noimage',
                OnlyBroken: f === 'broken'
            };
            $('fcList').innerHTML = '<div class="fieldDescription" style="padding:14px;">加载中…</div>';
            return ApiClient.getJSON(ApiClient.getUrl('FrameCover/Items', params)).then(function (r) {
                if (r && r.success === false) {
                    $('fcList').innerHTML = '<div class="fieldDescription" style="padding:14px;color:#e57373;">' + (r.message || '加载失败') + '</div>';
                    $('fcCount').textContent = '';
                    return;
                }
                var data = (r && r.data) || [];
                total = (r && r.total) || 0;
                renderList(data);
            }).catch(function (e) {
                $('fcList').innerHTML = '<div class="fieldDescription" style="padding:14px;color:#e57373;">列表加载失败：' + e + '</div>';
            });
        }

        function renderList(data) {
            var box = $('fcList');
            box.innerHTML = '';
            rows = {};
            rowEls = {};
            if (!data.length) {
                var f = currentFilter();
                var tip = f === 'noimage' ? '这个库里所有视频都有封面了。'
                    : f === 'broken' ? '这个库里没有封面文件丢失的条目。'
                    : f === 'strm' ? '这个库里没有 STRM 条目。'
                    : '没有条目。换个库、清掉搜索词，或换一个筛选条件。';
                box.innerHTML = '<div class="fieldDescription" style="padding:14px;">' + tip + '</div>';
            }
            data.forEach(function (it) {
                var row = document.createElement('div');
                row.style.cssText = 'display:flex;align-items:center;gap:10px;padding:6px 10px;cursor:pointer;border-bottom:1px solid rgba(255,255,255,.06);';
                row.addEventListener('mouseenter', function () { row.style.background = 'rgba(255,255,255,.06)'; });
                row.addEventListener('mouseleave', function () {
                    row.style.background = (current && current.id === String(it.id)) ? 'rgba(76,175,80,.16)' : 'transparent';
                });

                var main = document.createElement('div');
                main.style.cssText = 'flex:1;min-width:0;';
                var nm = document.createElement('div');
                nm.textContent = it.name + (it.year ? '（' + it.year + '）' : '');
                nm.style.cssText = 'font-size:14px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;';
                var meta = document.createElement('div');
                meta.className = 'fc-meta';
                meta.style.cssText = 'font-size:12px;color:#9a9a9a;display:flex;gap:8px;';
                var t = document.createElement('span'); t.textContent = it.type;
                meta.appendChild(t);
                if (it.runtime > 0) { var d = document.createElement('span'); d.textContent = fmt(it.runtime); meta.appendChild(d); }
                var badge = document.createElement('span');
                badge.textContent = it.isStrm ? 'STRM' : '本地';
                badge.style.cssText = 'padding:0 5px;border-radius:3px;font-size:11px;line-height:16px;' +
                    (it.isStrm ? 'background:#5c6bc0;color:#fff;' : 'background:#2e7d32;color:#fff;');
                meta.appendChild(badge);
                var flag = null;
                if (it.imageState === 'missing') {
                    flag = document.createElement('span'); flag.textContent = '无封面'; flag.style.cssText = 'color:#ef9a9a;';
                    meta.appendChild(flag);
                } else if (it.imageState === 'broken') {
                    flag = document.createElement('span'); flag.textContent = '封面文件丢了'; flag.style.cssText = 'color:#ffb74d;';
                    meta.appendChild(flag);
                }
                main.appendChild(nm); main.appendChild(meta);

                var thumb = document.createElement('img');
                thumb.className = 'fc-thumb';
                thumb.style.cssText = 'width:78px;height:44px;object-fit:cover;border-radius:4px;background:#1a1a1a;flex:none;';
                thumb.loading = 'lazy';
                if (it.imageState === 'ok') {
                    thumb.src = ApiClient.getUrl('Items/' + it.id + '/Images/Primary', { maxWidth: 156, quality: 70 });
                    rows[String(it.id)] = thumb;
                    thumb.addEventListener('error', function () {
                        thumb.removeAttribute('src');
                        thumb.style.background = '#3a2222';
                        rows[String(it.id)] = null;
                        if (!flag) {
                            flag = document.createElement('span'); flag.style.cssText = 'color:#ffb74d;';
                            flag.textContent = '图片打不开'; meta.appendChild(flag);
                        }
                    });
                } else if (it.imageState === 'broken') {
                    thumb.style.background = '#3a2222';
                }

                row.appendChild(thumb); row.appendChild(main);
                row.addEventListener('click', function () { selectItem(it); });
                rowEls[String(it.id)] = row;
                box.appendChild(row);
            });

            $('fcPrev').disabled = start <= 0;
            $('fcNext').disabled = start + limit >= total;
            $('fcCount').textContent = '共 ' + total + ' 条，当前显示第 ' + (total ? (start + 1) : 0) + '–' + Math.min(start + limit, total) + ' 条';
            if (current) highlight(current.id);
        }

        function highlight(id) {
            Array.prototype.forEach.call($('fcList').children, function (row) {
                row.style.background = 'transparent';
            });
            // 通过行元素查找：把当前 id 记录到 dataset 太啰嗦，直接按顺序再遍历一次
            var list = $('fcList');
            for (var i = 0; i < list.children.length; i++) {
                var r = list.children[i];
                var img = r.querySelector('img');
                if (img && rows[String(id)] === img) {
                    r.style.background = 'rgba(76,175,80,.16)';
                    break;
                }
            }
        }

        // ---------------- 选中条目 ----------------

        function selectItem(it) {
            current = { id: String(it.id), name: it.name, isStrm: it.isStrm };
            highlight(current.id);
            $('fcTitle').textContent = '2. 定画面 — ' + it.name;
            $('fcSource').textContent = '解析地址中…';
            $('fcCapture').disabled = true;
            $('fcCandidates').disabled = true;
            $('fcApply').disabled = true;
            lastSeconds = -1;
            usedTimes = [];
            $('fcCandWrap').style.display = 'none';
            var candSpan = $('fcCandidates').querySelector('span');
            if (candSpan) candSpan.textContent = '自动出 6 张候选';
            clearPreview();
            $('fcCropWrap').style.display = 'none';
            cropSrcB64 = null; rectNorm = null;
            cropCtx = { type: null, sec: null };
            resetVideo();

            ApiClient.getJSON(ApiClient.getUrl('FrameCover/Info', { ItemId: it.id, Probe: true })).then(function (r) {
                if (!current || current.id !== String(it.id)) return;
                if (!r || !r.success) {
                    $('fcSource').textContent = '解析失败：' + ((r && r.message) || '未知原因');
                    $('fcSource').style.color = '#e57373';
                    return;
                }
                var d = r.data;
                current = d;
                $('fcSource').style.color = '';
                var line = d.kindText + ' · ' + (d.sourceMasked || '');
                if (d.width && d.height) line += ' · ' + d.width + '×' + d.height;
                if (d.probeLog) line += ' · 探测提示：' + d.probeLog.slice(0, 160);
                $('fcSource').textContent = line;

                duration = d.duration || 0;
                $('fcSeek').max = duration > 0 ? duration : 100;
                $('fcSeek').value = 0;
                $('fcSeconds').value = '';
                updateTimeLabel(0, duration);

                $('fcCapture').disabled = false;
                $('fcCandidates').disabled = duration <= 0;
                mountVideo(d);
            }).catch(function (e) {
                $('fcSource').textContent = '解析请求失败：' + e;
                $('fcSource').style.color = '#e57373';
            });
        }

        function resetVideo() {
            var v = $('fcVideo');
            try { v.pause(); } catch (e) { }
            v.removeAttribute('src');
            try { v.load(); } catch (e) { }
            $('fcVideoHint').textContent = '';
        }

        function mountVideo(d) {
            var v = $('fcVideo');
            var direct = $('fcDirect').checked && d.isHttp && d.directUrl;
            var url = direct ? d.directUrl : streamUrl(d.id);
            $('fcVideoHint').textContent = direct
                ? '正在直连原始地址播放（不走 Emby）。若一直黑屏，取消勾选改用 Emby 代理。'
                : '';
            v.src = url;
            try { v.load(); } catch (e) { }
        }

        function updateTimeLabel(cur, dur) {
            $('fcTime').textContent = fmt(cur) + ' / ' + (dur > 0 ? fmt(dur) : '--:--:--');
        }

        function currentSeconds() {
            var fromBox = num($('fcSeconds').value, -1);
            if (fromBox >= 0) return fromBox;
            var fromSlider = num($('fcSeek').value, 0);
            var v = $('fcVideo');
            if (!isFinite(v.duration) && duration > 0) return fromSlider;
            return fromSlider;
        }

        function seekTo(sec) {
            if (!current) return;
            if (sec < 0) sec = 0;
            if (duration > 0 && sec > duration) sec = duration;
            $('fcSeek').value = sec;
            $('fcSeconds').value = sec.toFixed(1);
            updateTimeLabel(sec, duration);
            var v = $('fcVideo');
            try { if (v.src) v.currentTime = sec; } catch (e) { }
        }

        // ---------------- 截图 ----------------

        // 三个位置各自独立：自己的时间点、自己的裁切矩形、自己确认过的图
        var slots = {};

        function slotEls() {
            return Array.prototype.slice.call(view.querySelectorAll('.fc-slot'));
        }

        function slotState(t) {
            if (!slots[t]) slots[t] = { seconds: null, b64: null, rect: null, w: 0, h: 0 };
            return slots[t];
        }

        function activeType() { return $('fcType').value; }

        function confirmedCount() {
            var n = 0;
            ['Primary', 'Backdrop', 'Thumb'].forEach(function (t) {
                if (slots[t] && slots[t].b64) n++;
            });
            return n;
        }

        function resetSlots() {
            slots = {};
            renderSlots();
        }

        function commitSlot(t, sec, b64, w, h, rect) {
            var st = slotState(t);
            st.seconds = sec;
            st.b64 = b64;
            st.w = w;
            st.h = h;
            st.rect = rect || null;
            var m = $('fcCrop').value || '';
            st.crop = (m === 'rect') ? '' : m;   // 记住这个位置当时选的裁切方式
            renderSlots();
        }

        function renderSlots() {
            var active = activeType();
            slotEls().forEach(function (s) {
                var t = s.getAttribute('data-type');
                var img = s.querySelector('img');
                var frame = s.querySelector('.fc-slot-frame');
                var statusEl = s.querySelector('.fc-slot-status');
                var st = slots[t];
                var baseRatio = (t === 'Primary') ? 2 / 3 : 16 / 9;

                if (frame) frame.style.borderColor = (t === active) ? '#4caf50' : 'transparent';

                if (st && st.b64) {
                    if (frame) frame.style.aspectRatio = (st.w > 0 && st.h > 0) ? String(st.w / st.h) : String(baseRatio);
                    if (img) {
                        // 图的比例和 Emby 那个位置的比例差得多时，改成完整显示，避免看着像"没出图"
                        img.style.objectFit = (st.w > 0 && st.h > 0 && Math.abs(st.w / st.h - baseRatio) > 0.08) ? 'contain' : 'cover';
                        img.src = 'data:image/jpeg;base64,' + st.b64;
                        img.style.display = 'block';
                    }
                    if (statusEl) {
                        statusEl.textContent = '已锁定 · ' + fmt(st.seconds) + ' · ' + st.w + '×' + st.h + (st.rect ? ' · 拖框' : '');
                        statusEl.style.color = '#9ccc65';
                    }
                } else {
                    if (frame) frame.style.aspectRatio = String(baseRatio);
                    if (img) {
                        img.style.objectFit = 'cover';
                        img.style.display = 'none';
                        img.removeAttribute('src');
                    }
                    if (statusEl) { statusEl.textContent = '未确认'; statusEl.style.color = '#9a9a9a'; }
                }
            });

            var ph = $('fcPlaceholder');
            if (ph) ph.style.display = confirmedCount() ? 'none' : '';

            var n = confirmedCount();
            var apply = $('fcApply');
            apply.disabled = n === 0;
            var sp = apply.querySelector('span');
            if (sp) sp.textContent = n ? ('应用全部（' + n + ' 张）') : '应用全部';
        }

        function highlightSlot() { renderSlots(); }

        function clearPreview() {
            resetSlots();
        }

        function showPreview() { renderSlots(); }

        function baseCapturePayload(sec) {
            return {
                ItemId: parseInt(current.id, 10),
                Seconds: sec,
                Width: parseInt($('fcWidth').value, 10) || 0,
                Quality: 0
            };
        }

        // 截取当前帧用；应用走 ApplyAll，不需要在这里拼裁切
        function capturePayload(sec) {
            var p = baseCapturePayload(sec);
            var mode = $('fcCrop').value || '';
            if (mode !== 'rect') p.Crop = mode;
            return p;
        }

        // ---------------- 手动框选裁切 ----------------

        var cropSrcB64 = null;            // 整幅画面（用于拖框）
        var rectNorm = null;              // 当前框的归一化矩形
        var cropCtx = { type: null, sec: null };   // 这次框选是给哪个位置、哪个时间点的

        function ratioForType() {
            var t = cropCtx.type || activeType();
            return t === 'Primary' ? 2 / 3 : 16 / 9;
        }

        function openCropEditor(b64, type, sec) {
            cropSrcB64 = b64;
            rectNorm = null;
            cropCtx = { type: type || activeType(), sec: sec };
            var wrap = $('fcCropWrap');
            if (!wrap) return;
            wrap.style.display = '';
            var img = $('fcCropSrc');
            var box = $('fcCropBox');
            box.removeAttribute('data-x'); box.removeAttribute('data-y');
            img.onload = function () { layoutCropBox(); };
            img.src = 'data:image/jpeg;base64,' + b64;
            if (img.complete) layoutCropBox();
        }

        function layoutCropBox() {
            var img = $('fcCropSrc'), box = $('fcCropBox');
            if (!img || !box) return;
            var w = img.clientWidth, h = img.clientHeight;
            if (!w || !h) return;
            var r = ratioForType();
            var bw = Math.min(w, h * r), bh = bw / r;
            var left = parseFloat(box.dataset.x);
            var top = parseFloat(box.dataset.y);
            if (!isFinite(left)) left = (w - bw) / 2;
            if (!isFinite(top)) top = (h - bh) / 2;
            left = Math.max(0, Math.min(w - bw, left));
            top = Math.max(0, Math.min(h - bh, top));
            box.style.width = bw + 'px';
            box.style.height = bh + 'px';
            box.style.left = left + 'px';
            box.style.top = top + 'px';
            updateCropInfo();
        }

        function updateCropInfo() {
            var img = $('fcCropSrc'), box = $('fcCropBox');
            var w = img.clientWidth || 1, h = img.clientHeight || 1;
            var l = parseFloat(box.style.left) || 0, t = parseFloat(box.style.top) || 0;
            var bw = box.offsetWidth, bh = box.offsetHeight;
            rectNorm = { x: l / w, y: t / h, w: bw / w, h: bh / h };
            box.dataset.x = l; box.dataset.y = t;
            var info = $('fcCropInfo');
            if (info) {
                info.textContent = '保留：左 ' + (rectNorm.x * 100).toFixed(1) + '%、上 ' + (rectNorm.y * 100).toFixed(1) +
                    '%，占画面 ' + (rectNorm.w * 100).toFixed(1) + '% × ' + (rectNorm.h * 100).toFixed(1) + '%';
            }
        }

        function bindCropDrag() {
            var box = $('fcCropBox');
            if (!box) return;
            var dragging = false, sx = 0, sy = 0, ox = 0, oy = 0;

            box.addEventListener('pointerdown', function (e) {
                dragging = true;
                sx = e.clientX; sy = e.clientY;
                ox = parseFloat(box.style.left) || 0;
                oy = parseFloat(box.style.top) || 0;
                try { box.setPointerCapture(e.pointerId); } catch (err) { }
                e.preventDefault();
            });

            box.addEventListener('pointermove', function (e) {
                if (!dragging) return;
                var img = $('fcCropSrc');
                var w = img.clientWidth, h = img.clientHeight;
                var bw = box.offsetWidth, bh = box.offsetHeight;
                var nl = Math.max(0, Math.min(w - bw, ox + (e.clientX - sx)));
                var nt = Math.max(0, Math.min(h - bh, oy + (e.clientY - sy)));
                box.style.left = nl + 'px';
                box.style.top = nt + 'px';
                updateCropInfo();
                e.preventDefault();
            });

            function stop(e) {
                if (!dragging) return;
                dragging = false;
                try { box.releasePointerCapture(e.pointerId); } catch (err) { }
            }
            box.addEventListener('pointerup', stop);
            box.addEventListener('pointercancel', stop);
        }

        function doCropConfirm() {
            if (!current || !current.id) { status('先选视频', true); return; }
            if (!rectNorm) { status('先拖一下绿框', true); return; }
            var t = cropCtx.type || activeType();
            var sec = cropCtx.sec;
            if (sec === null || !isFinite(sec)) sec = currentSeconds();

            var p = baseCapturePayload(sec);
            p.Crop = 'rect';
            p.RectX = rectNorm.x; p.RectY = rectNorm.y; p.RectW = rectNorm.w; p.RectH = rectNorm.h;

            $('fcCropApply').disabled = true;
            status('按框裁切中…');
            ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl('FrameCover/Capture'),
                data: JSON.stringify(p),
                contentType: 'application/json',
                dataType: 'json'
            }).then(function (r) {
                $('fcCropApply').disabled = false;
                if (!r || !r.success) { status((r && r.message) || '裁切失败', true); return; }
                // 只锁当前这个位置，另外两个不动
                commitSlot(t, sec, r.image, r.width, r.height, { x: p.RectX, y: p.RectY, w: p.RectW, h: p.RectH });
                $('fcCropWrap').style.display = 'none';
                status(slotName(t) + ' 已锁定：' + fmt(sec) + '，' + r.width + '×' + r.height +
                    '（' + Math.round(r.bytes / 1024) + 'KB）。想改就再截一次，不影响其它两个位置');
            }).catch(function (e) {
                $('fcCropApply').disabled = false;
                status('裁切请求失败：' + e, true);
            });
        }

        function slotName(t) {
            return t === 'Backdrop' ? '背景图' : (t === 'Thumb' ? '缩略图' : '主图');
        }

        function doCapture() {
            if (!current || !current.id) { status('先在列表里选一个视频', true); return; }
            var sec = currentSeconds();
            var mode = $('fcCrop').value || '';
            var t = activeType();
            status(slotName(t) + '：服务端抽帧中…（网络源可能要几秒）');
            $('fcCapture').disabled = true; $('fcCandidates').disabled = true;

            // 自定义区域模式先拿整幅画面，交给后面的拖框步骤
            var payload = baseCapturePayload(sec);
            payload.Crop = (mode === 'rect') ? '' : mode;

            ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl('FrameCover/Capture'),
                data: JSON.stringify(payload),
                contentType: 'application/json',
                dataType: 'json'
            }).then(function (r) {
                $('fcCapture').disabled = false;
                if (!current || duration > 0) $('fcCandidates').disabled = duration <= 0;
                if (!r || !r.success) { status((r && r.message) || '抽帧失败', true); return; }
                lastSeconds = sec;
                if (mode === 'rect') {
                    openCropEditor(r.image, t, sec);
                    status('已取到 ' + slotName(t) + ' 用的整幅画面（' + r.width + '×' + r.height + '），拖动绿框后点「确认裁切」');
                    return;
                }
                $('fcCropWrap').style.display = 'none';
                // 只更新当前选中的这个位置
                commitSlot(t, sec, r.image, r.width, r.height, null);
                status(slotName(t) + ' 已锁定：' + fmt(sec) + '（' + r.width + '×' + r.height +
                    '，' + Math.round(r.bytes / 1024) + 'KB，' + r.kindText + '）');
            }).catch(function (e) {
                $('fcCapture').disabled = false;
                status('抽帧请求失败：' + e, true);
            });
        }

        var usedTimes = [], candBusy = false;

        // 每次在时间轴上分段随机取点，避开已经出现过的位置 → 可以一直「换一批」
        function makeCandidateTimes(count) {
            var from = duration * 0.05, to = duration * 0.95;
            var seg = (to - from) / count, out = [];
            for (var i = 0; i < count; i++) {
                var pick = -1;
                for (var t = 0; t < 40; t++) {
                    var sec = Math.round((from + seg * i + Math.random() * seg) * 10) / 10;
                    var clash = false;
                    for (var k = 0; k < usedTimes.length; k++) {
                        if (Math.abs(usedTimes[k] - sec) < 8) { clash = true; break; }
                    }
                    if (!clash) { pick = sec; break; }
                }
                if (pick < 0) pick = Math.round((from + seg * (i + 0.5)) * 10) / 10;
                usedTimes.push(pick);
                out.push(pick);
            }
            if (usedTimes.length > 120) usedTimes = usedTimes.slice(-40);
            return out;
        }

        function doCandidates() {
            if (!current || !current.id) { status('先选视频', true); return; }
            if (candBusy) return;
            if (!(duration > 0)) { status('还没拿到时长，没法自动取点；直接拖进度条截图就行', true); return; }

            candBusy = true;
            $('fcCandidates').disabled = true;
            $('fcCapture').disabled = true;

            var times = makeCandidateTimes(6);
            var grid = $('fcCandGrid');
            grid.innerHTML = '';
            $('fcCandWrap').style.display = '';

            var cards = [];
            times.forEach(function (sec) {
                var card = document.createElement('div');
                card.style.cssText = 'position:relative;border-radius:6px;overflow:hidden;background:#111;border:2px solid transparent;min-height:100px;display:grid;place-items:center;';
                var tip = document.createElement('div');
                tip.textContent = '排队中 ' + fmt(sec);
                tip.style.cssText = 'color:#777;font-size:12px;';
                card.appendChild(tip);
                grid.appendChild(card);
                cards.push(card);
            });

            function step(i) {
                if (i >= times.length) {
                    candBusy = false;
                    $('fcCandidates').disabled = false;
                    $('fcCapture').disabled = false;
                    var sp = $('fcCandidates').querySelector('span');
                    if (sp) sp.textContent = '换一批候选';
                    status('候选帧已出，点一张挑画面；不满意就再点「换一批候选」');
                    return;
                }
                status('正在抽候选帧 ' + (i + 1) + '/' + times.length + '…');
                var candPayload = {
                    ItemId: parseInt(current.id, 10),
                    Seconds: times[i],
                    Width: 480,
                    Quality: 4,
                    Crop: ($('fcCrop').value === 'rect') ? '' : ($('fcCrop').value || '')
                };
                ApiClient.ajax({
                    type: 'POST',
                    url: ApiClient.getUrl('FrameCover/Capture'),
                    data: JSON.stringify(candPayload),
                    contentType: 'application/json',
                    dataType: 'json'
                }).then(function (r) {
                    fillCandidateCard(cards[i], times[i], r);
                    step(i + 1);
                }).catch(function () {
                    fillCandidateCard(cards[i], times[i], null);
                    step(i + 1);
                });
            }
            step(0);
        }

        function fillCandidateCard(card, sec, r) {
            card.innerHTML = '';
            card.style.cursor = 'pointer';
            if (r && r.success) {
                var img = document.createElement('img');
                img.src = 'data:image/jpeg;base64,' + r.image;
                img.style.cssText = 'width:100%;display:block;';
                card.appendChild(img);
                card.addEventListener('click', function () {
                    seekTo(sec);
                    lastSeconds = sec;
                    highlightCandidate(card);
                    var t = activeType();
                    if ($('fcCrop').value === 'rect') {
                        // 自定义区域模式：候选帧只用来挑时间点，选中后再拖框，只影响当前这个位置
                        openCropEditor(r.image, t, sec);
                        status('已选中 ' + fmt(sec) + '，拖动绿框后点「确认裁切」锁定' + slotName(t));
                        return;
                    }
                    // 候选图是 480 宽的缩略图，只用来占位，真正写入时按这个时间点重抽
                    commitSlot(t, sec, r.image, r.width || 480, r.height || 0, null);
                    status(slotName(t) + ' 已锁定 ' + fmt(sec) + '；应用时会按原画重抽这一帧');
                });
            } else {
                var bad = document.createElement('div');
                bad.textContent = '这一帧抽不出来';
                bad.style.cssText = 'color:#888;font-size:12px;padding:24px 6px;text-align:center;';
                card.appendChild(bad);
            }
            var tag = document.createElement('div');
            tag.textContent = fmt(sec);
            tag.style.cssText = 'position:absolute;left:6px;bottom:6px;padding:1px 6px;border-radius:4px;background:rgba(0,0,0,.65);color:#fff;font-size:12px;';
            card.appendChild(tag);
        }

        function highlightCandidate(card) {
            Array.prototype.forEach.call($('fcCandGrid').children, function (c) { c.style.borderColor = 'transparent'; });
            card.style.borderColor = '#4caf50';
        }
        function doApply() {
            if (!current) { status('先在列表里选一个视频', true); return; }
            var n = confirmedCount();
            if (!n) { status('三个位置都还没锁定画面', true); return; }

            var images = [];
            ['Primary', 'Backdrop', 'Thumb'].forEach(function (t) {
                var st = slots[t];
                if (!st || !st.b64) return;
                var img = {
                    ImageType: t,
                    Seconds: st.seconds,
                    Width: parseInt($('fcWidth').value, 10) || 0,
                    Quality: 0,
                    Crop: st.rect ? 'rect' : (st.crop || '')
                };
                if (st.rect) {
                    img.RectX = st.rect.x; img.RectY = st.rect.y;
                    img.RectW = st.rect.w; img.RectH = st.rect.h;
                }
                images.push(img);
            });

            var payload = {
                ItemId: parseInt(current.id, 10),
                SaveMode: $('fcSave').value || 'metadata',
                SaveDir: ($('fcSaveDir').value || '').trim(),
                Images: images
            };

            status('统一写入 ' + images.length + ' 张图…');
            $('fcApply').disabled = true; $('fcCapture').disabled = true;

            ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl('FrameCover/ApplyAll'),
                data: JSON.stringify(payload),
                contentType: 'application/json',
                dataType: 'json'
            }).then(function (r) {
                $('fcApply').disabled = false; $('fcCapture').disabled = false;
                if (!r || !r.success) { status((r && r.message) || '写入失败', true); return; }
                status(r.message);
                toast(r.message);
                if (r.imageType) refreshRowImage(current.id, r.imageType);
                else refreshRowImage(current.id, 'Primary');
                // 写完清空锁定状态，避免误以为还是待提交
                resetSlots();
            }).catch(function (e) {
                $('fcApply').disabled = false; $('fcCapture').disabled = false;
                status('写入请求失败：' + e, true);
            });
        }

        function refreshRowImage(id, imageType) {
            var key = String(id);
            var type = imageType || 'Primary';
            var url = ApiClient.getUrl('Items/' + id + '/Images/' + type, { maxWidth: 156, quality: 70, tag: Date.now() });
            var row = rowEls[key];

            // 只有主图会出现在列表缩略图上
            if (type === 'Primary') {
                var img = rows[key];
                if (!img && row) {
                    img = document.createElement('img');
                    img.className = 'fc-thumb';
                    img.style.cssText = 'width:78px;height:44px;object-fit:cover;border-radius:4px;background:#1a1a1a;flex:none;';
                    row.insertBefore(img, row.firstChild);
                    rows[key] = img;
                }
                if (img) { img.style.display = ''; img.src = url; }
            }

            // 把「无封面 / 封面文件丢了 / 图片打不开」换掉
            if (row) {
                var meta = row.querySelector('.fc-meta');
                if (meta) {
                    Array.prototype.slice.call(meta.children).forEach(function (n) {
                        var t = n.textContent;
                        if (t === '无封面' || t === '封面文件丢了' || t === '图片打不开') {
                            n.parentNode.removeChild(n);
                        }
                    });
                    var tag = document.createElement('span');
                    tag.textContent = (type === 'Primary' ? '主图' : type === 'Backdrop' ? '背景图' : '缩略图') + '已更新';
                    tag.style.cssText = 'color:#9ccc65;';
                    meta.appendChild(tag);
                }
            }
        }

        // ---------------- 事件绑定 ----------------

        $('fcLibrary').addEventListener('change', function () { loadItems(true); });
        $('fcFilter').addEventListener('change', function () { loadItems(true); });
        $('fcReload').addEventListener('click', function () { loadItems(true); });
        $('fcPrev').addEventListener('click', function () { if (start > 0) { start = Math.max(0, start - limit); loadItems(false); } });
        $('fcNext').addEventListener('click', function () { if (start + limit < total) { start += limit; loadItems(false); } });
        $('fcSearch').addEventListener('input', function () {
            if (searchTimer) clearTimeout(searchTimer);
            searchTimer = setTimeout(function () { loadItems(true); }, 450);
        });

        $('fcSeek').addEventListener('input', function () {
            dragging = true;
            var sec = num($('fcSeek').value, 0);
            $('fcSeconds').value = sec.toFixed(1);
            updateTimeLabel(sec, duration);
            var v = $('fcVideo');
            try { if (v.src) v.currentTime = sec; } catch (e) { }
        });
        $('fcSeek').addEventListener('change', function () { dragging = false; });

        $('fcSeconds').addEventListener('change', function () {
            var sec = num($('fcSeconds').value, -1);
            if (sec >= 0) seekTo(sec);
        });

        Array.prototype.forEach.call(view.querySelectorAll('.fc-nudge'), function (btn) {
            btn.addEventListener('click', function () {
                if (!current) return;
                var d = parseFloat(btn.getAttribute('data-d'));
                seekTo(currentSeconds() + d);
            });
        });

        $('fcDirect').addEventListener('change', function () { if (current) mountVideo(current); });

        $('fcVideo').addEventListener('loadedmetadata', function () {
            var v = $('fcVideo');
            if (isFinite(v.duration) && v.duration > 0) {
                duration = v.duration;
                $('fcSeek').max = duration;
                $('fcCandidates').disabled = false;
                updateTimeLabel(num($('fcSeek').value, 0), duration);
            }
            $('fcVideoHint').textContent = '';
        });
        $('fcVideo').addEventListener('timeupdate', function () {
            if (dragging) return;
            var v = $('fcVideo');
            if (!isFinite(v.currentTime)) return;
            $('fcSeek').value = v.currentTime;
            $('fcSeconds').value = v.currentTime.toFixed(1);
            updateTimeLabel(v.currentTime, duration);
        });
        $('fcVideo').addEventListener('error', function () {
            $('fcVideoHint').textContent = '播放器打不开这个源（STRM 目标需鉴权/跨域，或浏览器不支持该编码）。'
                + '没关系：手动填秒数或拖进度条，点「截取当前帧」由服务器抽帧，不走浏览器。';
        });

        $('fcType').addEventListener('change', function () {
            // 只切换「现在在给哪个位置做图」，已锁定的另外两个位置一律不动
            highlightSlot();
            var t = activeType();
            if ($('fcCropWrap').style.display !== 'none' && cropCtx.type && cropCtx.type !== t) {
                // 正在编辑另一个位置的框：收起来，避免误以为框还绑定在新位置
                $('fcCropWrap').style.display = 'none';
            }
            var st = slots[t];
            status(st && st.b64
                ? (slotName(t) + ' 已锁定 ' + fmt(st.seconds) + '，要换就重新截一次')
                : ('现在给' + slotName(t) + '选画面'));
        });
        $('fcSave').addEventListener('change', function () {
            $('fcSaveDirWrap').style.display = this.value === 'custom' ? '' : 'none';
        });
        $('fcCrop').addEventListener('change', function () {
            var wrap = $('fcCropWrap');
            if (this.value === 'rect') {
                if (cropSrcB64) { wrap.style.display = ''; layoutCropBox(); }
                status('点「截取当前帧」拿整幅画面，再拖框选位置');
            } else {
                wrap.style.display = 'none';
                cropCtx = { type: null, sec: null };
                status('裁切方式变了，重新点一次「截取当前帧」看新效果');
            }
        });
        bindCropDrag();
        // 点某个位置的图 / 名字，就把「写入为」切到那个位置
        slotEls().forEach(function (s) {
            var t = s.getAttribute('data-type');
            s.addEventListener('click', function (e) {
                if (e.target && e.target.classList && e.target.classList.contains('fc-slot-clear')) return;
                $('fcType').value = t;
                highlightSlot();
                var st = slots[t];
                if (!st || !st.b64) $('fcCropWrap').style.display = 'none';
                status(fmtSlotHint(t));
            });
            var btn = s.querySelector('.fc-slot-clear');
            var im = s.querySelector('img');
            if (im) im.addEventListener('error', function () {
                status(slotName(t) + ' 的预览图没能显示出来（不影响写入），状态行里的秒数和尺寸才是实际结果', true);
            });
            if (btn) {
                btn.addEventListener('click', function (e) {
                    e.stopPropagation();
                    slots[t] = { seconds: null, b64: null, rect: null, w: 0, h: 0 };
                    if (cropCtx.type === t) $('fcCropWrap').style.display = 'none';
                    renderSlots();
                    status(slotName(t) + ' 已清空，重新截一次即可');
                });
            }
        });

        function fmtSlotHint(t) {
            var st = slots[t];
            if (st && st.b64) return slotName(t) + ' 已锁定 ' + fmt(st.seconds) + '；要换就重新截一次，不影响其它位置';
            return '现在给' + slotName(t) + '选画面：拖进度条 / 填秒数，再点「截取当前帧」';
        }
        $('fcCropApply').addEventListener('click', doCropConfirm);
        $('fcCapture').addEventListener('click', doCapture);
        $('fcCandidates').addEventListener('click', doCandidates);
        $('fcApply').addEventListener('click', doApply);

        // ---------------- 初始化 ----------------

        $('fcWidth').value = '0';
        status('加载媒体库…');
        loadLibraries().then(function () {
            status('');
            return loadItems(true);
        }).catch(function (e) {
            status('初始化失败：' + e, true);
        });
    }

    return FrameCoverController;
});
