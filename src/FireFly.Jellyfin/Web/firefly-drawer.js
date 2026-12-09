/* 萤火虫 FireFly：获取资源抽屉（选季、版本列表、分集）和任务列表。 */
(function () {
  'use strict';
  var F = window.FireFlyApp;
  if (!F || F.loaded_drawer) return;
  F.loaded_drawer = true;

  // 前面文件里的函数
  var T = F.T, el = F.el, api = F.api, gb = F.gb, speed = F.speed, resLabel = F.resLabel, date = F.date;

  var pollTimer = null;

  var drawer = null;
  var toastTimer = null;

  function openDrawer() {
    if (drawer) return drawer;
    var tabs = el('div', { class: 'ff-tabs', role: 'tablist' });
    var body = el('div', { class: 'ff-dbody' });
    var title = el('div', { class: 'ff-dtitle' });
    var sub = el('div', { class: 'ff-dsub' });
    var refresh = el('button', { class: 'ff-icon-btn', title: T('重新搜索'), 'aria-label': T('重新搜索'), style: 'display:none', onclick: function () { if (drawer && drawer.view === 'search') runSearch(true); } }, [icon('refresh')]);
    var backdrop = el('div', { class: 'ff-backdrop', onclick: closeDrawer });
    var panel = el('aside', { class: 'ff-drawer', role: 'dialog', 'aria-modal': 'true' }, [
      el('div', { class: 'ff-dhead' }, [
        el('div', { class: 'ff-dheading' }, [sub, title]),
        refresh,
        el('button', { class: 'ff-icon-btn', title: T('关闭（Esc）'), 'aria-label': T('关闭'), onclick: closeDrawer }, [icon('close')]),
      ]),
      tabs,
      body,
    ]);
    var root = el('div', { class: 'ff-drawer-root' }, [backdrop, panel]);
    document.body.appendChild(root);
    drawer = { root: root, panel: panel, tabs: tabs, body: body, title: title, sub: sub, refresh: refresh, view: null, search: null, cache: {} };
    document.addEventListener('keydown', onDrawerKey, true);
    requestAnimationFrame(function () { requestAnimationFrame(function () { root.classList.add('ff-open'); }); });
    return drawer;
  }

  function closeDrawer() {
    if (!drawer) return;
    stopPoll();
    if (drawer.search && drawer.search.searchController) drawer.search.searchController.abort();
    var root = drawer.root;
    drawer = null;
    document.removeEventListener('keydown', onDrawerKey, true);
    root.classList.remove('ff-open');
    setTimeout(function () { root.remove(); }, 300);
  }

  function onDrawerKey(e) {
    if (e.key === 'Escape' && drawer) { e.stopPropagation(); closeDrawer(); }
  }

  function stopPoll() { if (pollTimer) { clearInterval(pollTimer); pollTimer = null; } }

  function icon(name, cls) { return el('span', { class: 'material-icons ' + (cls || ''), text: name, 'aria-hidden': 'true' }); }

  function renderTabs() {
    var d = drawer;
    d.tabs.innerHTML = '';
    var list = [];
    if (d.search) list.push({ key: 'search', label: T('资源版本') });
    list.push({ key: 'tasks', label: T('下载任务') });
    list.forEach(function (t) {
      d.tabs.appendChild(el('button', {
        class: 'ff-tab' + (d.view === t.key ? ' ff-on' : ''), role: 'tab', 'data-tab': t.key,
        onclick: function () { if (d.view !== t.key) (t.key === 'tasks' ? showTasks : showSearchView)(); },
      }, [t.label, t.key === 'tasks' ? el('span', { class: 'ff-tab-count', 'data-count': '' }) : null]));
    });
    refreshTaskCount();
  }

  // 切换视图：旧内容淡出、新内容淡入，抽屉本身不动
  function switchView(view, title, sub) {
    var d = drawer;
    stopPoll();
    d.view = view;
    d.title.textContent = title;
    d.sub.textContent = sub;
    d.refresh.style.display = view === 'search' ? '' : 'none';
    removeRail();
    renderTabs();
    var content = el('div', { class: 'ff-view-anim' });
    d.body.innerHTML = '';
    d.body.appendChild(content);
    d.body.scrollTop = 0;
    return content;
  }

  function message(body, text, cls) { body.innerHTML = ''; body.appendChild(el('div', { class: 'ff-msg ' + (cls || ''), text: text })); }

  function emptyState(box, iconName, text, extra) {
    box.innerHTML = '';
    box.appendChild(el('div', { class: 'ff-empty' }, [icon(iconName, 'ff-empty-icon'), el('div', { text: text }), extra || null]));
  }

  function skeleton(box, n) {
    box.innerHTML = '';
    for (var i = 0; i < n; i++) {
      box.appendChild(el('div', { class: 'ff-rcard ff-skel' }, [
        el('div', { class: 'ff-skel-line', style: 'width:' + (70 + (i * 13) % 25) + '%' }),
        el('div', { class: 'ff-skel-line ff-skel-short' }),
      ]));
    }
  }

  function toast(text, action, isError) {
    var old = document.querySelector('.ff-toast');
    if (old) old.remove();
    if (toastTimer) clearTimeout(toastTimer);
    var t = el('div', { class: 'ff-toast' + (isError ? ' ff-toast-err' : '') }, [icon(isError ? 'error_outline' : 'check_circle'), el('span', { text: text }),
      action ? el('button', { class: 'ff-toast-btn', text: action.label, onclick: function () { t.remove(); action.run(); } }) : null]);
    if (drawer) t.classList.add('ff-toast-drawer');
    document.body.appendChild(t);
    requestAnimationFrame(function () { t.classList.add('ff-show'); });
    toastTimer = setTimeout(function () { t.classList.remove('ff-show'); setTimeout(function () { t.remove(); }, 300); }, 4000);
  }

  function refreshTaskCount() {
    if (!drawer) return;
    var badge = drawer.tabs.querySelector('[data-count]');
    var tasks = drawer.cache.tasks;
    if (!badge || !tasks) return;
    var active = tasks.filter(function (t) { return ['Submitted', 'Downloading', 'Stalled', 'Archiving'].indexOf(t.state) >= 0; }).length;
    badge.textContent = active ? String(active) : '';
    badge.style.display = active ? '' : 'none';
  }

  // ---------- 获取资源 ----------
  function openSearch(request, label) {
    openDrawer();
    drawer.search = { request: request, label: label, result: null, seasons: null };
    showSearchView();
    // 后台取一次任务数，给"下载任务"标签上的角标用
    api('GET', 'tasks').then(function (tasks) { if (drawer) { drawer.cache.tasks = tasks; refreshTaskCount(); } }).catch(function () {});
  }

  function showSearchView() {
    var s = drawer.search;
    var content = switchView('search', s.label, T('获取资源'));
    var seasonBar = el('div', { class: 'ff-seasonbar' });
    var packSlot = el('div', { class: 'ff-packslot' });
    var list = el('div', { class: 'ff-rlist' });
    // 独立版（宿主设置了 F.quark）多一个"夸克网盘"来源：存进网盘，由 AutoOrganizer 下载整理
    if (F.quark) content.appendChild(modeSwitch());
    content.appendChild(el('div', { class: 'ff-seasonrow' }, [seasonBar, packSlot]));
    content.appendChild(list);
    s.list = list;
    s.packSlot = packSlot;
    if (s.request.kind === 'Series') {
      var q = s.request.itemId ? 'seasons?itemId=' + s.request.itemId : 'seasons?tmdbId=' + (s.request.tmdbId || '');
      var ready = s.seasons ? Promise.resolve({ seasons: s.seasons }) : api('GET', q);
      ready.then(function (r) {
        s.seasons = r.seasons;
        if (!s.request.season || r.seasons.indexOf(s.request.season) < 0) s.request.season = r.seasons[0];
        renderSeasons(seasonBar);
        showCurrent();
      }).catch(function () { runSearch(false); });
    } else {
      showCurrent();
    }
  }

  function showCurrent() {
    var s = drawer.search;
    if (s.mode === 'quark') { s.quark ? renderQuark(s.quark) : runSearch(false); return; }
    s.result ? renderReleases(s.result) : runSearch(false);
  }

  function modeSwitch() {
    var s = drawer.search;
    s.mode = s.mode || 'magnet';
    var bar = el('div', { class: 'ff-modebar', role: 'tablist' });
    [{ key: 'magnet', label: '磁力', icon: 'bolt' }, { key: 'quark', label: '夸克网盘', icon: 'cloud' }].forEach(function (m) {
      bar.appendChild(el('button', { class: 'ff-fopt' + (s.mode === m.key ? ' ff-on' : ''), role: 'tab', 'aria-selected': String(s.mode === m.key), onclick: function () {
        if (s.mode === m.key) return;
        s.mode = m.key;
        Array.prototype.forEach.call(bar.children, function (b, i) { var on = i === (m.key === 'magnet' ? 0 : 1); b.classList.toggle('ff-on', on); b.setAttribute('aria-selected', String(on)); });
        if (s.searchController) s.searchController.abort();
        removeRail();
        if (s.packSlot) s.packSlot.innerHTML = '';
        showCurrent();
      } }, [icon(m.icon), el('span', { text: T(m.label) })]));
    });
    return bar;
  }

  function renderSeasons(bar) {
    var s = drawer.search;
    bar.innerHTML = '';
    if (!s.seasons || s.seasons.length < 2) {
      if (s.seasons) bar.appendChild(el('span', { class: 'ff-dim', text: T('第 {n} 季', { n: s.seasons[0] }) }));
      return;
    }
    s.seasons.forEach(function (n) {
      bar.appendChild(el('button', {
        class: 'ff-fopt' + (n === s.request.season ? ' ff-on' : ''), text: T('第 {n} 季', { n: n }),
        onclick: function () { if (s.request.season === n) return; s.request.season = n; s.packTab = null; s.result = null; s.quark = null; renderSeasons(bar); runSearch(false); },
      }));
    });
  }

  function runSearch(refresh) {
    var s = drawer.search;
    if (s.mode === 'quark') { runQuarkSearch(refresh); return; }
    var list = s.list;
    if (s.searchController) s.searchController.abort();
    var controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
    s.searchController = controller;
    removeRail();
    if (s.packSlot) s.packSlot.innerHTML = '';
    skeleton(list, 4);
    list.insertBefore(el('div', { class: 'ff-hint', text: refresh ? T('正在重新搜索…') : T('正在搜索资源…') }), list.firstChild);
    s.request.refresh = refresh;
    var mine = s;
    var season = s.request.season;
    var retried = false;

    function current() {
      return !(controller && controller.signal.aborted) && drawer && drawer.search === mine && mine.request.season === season;
    }

    // 两步搜索：先拿优选结果马上展示；还不够时再异步请求降级结果，回来后整体重绘
    function fetchFallback() {
      var body = Object.assign({}, s.request, { stage: 'fallback' });
      api('POST', 'search', body, { signal: controller ? controller.signal : undefined }).then(function (r) {
        if (!current()) return;
        mine.result = r;
        if (drawer.view === 'search') renderReleases(r);
      }).catch(function (e) {
        if (e && e.name === 'AbortError') return;
        if (!current()) return;
        var hint = mine.list.querySelector('.ff-more');
        if (hint) hint.textContent = T('补充搜索失败，可点右上角刷新重试');
      });
    }

    function fetchSearch() {
      var body = Object.assign({}, s.request, { stage: 'preferred' });
      api('POST', 'search', body, { signal: controller ? controller.signal : undefined }).then(function (r) {
        if (!current()) return;
        mine.result = r;
        if (drawer.view === 'search') {
          if (r.needsFallback && !r.releases.length) {
            skeleton(list, 4);
            list.insertBefore(el('div', { class: 'ff-hint ff-more', text: T('没有找到优选资源，正在扩大搜索范围…') }), list.firstChild);
          } else {
            renderReleases(r);
            if (r.needsFallback) list.insertBefore(el('div', { class: 'ff-hint ff-more', text: T('正在补充更多资源…') }), list.firstChild);
          }
        }
        if (r.needsFallback) fetchFallback();
      }).catch(function (e) {
        if (e && e.name === 'AbortError') return;
        if (controller && controller.signal.aborted) return;
        // fetch 的网络层失败没有 HTTP status；切季/重启时偶发。搜索是只读请求，自动重试一次。
        if (!e.status && !retried) {
          retried = true;
          if (!drawer || drawer.search !== mine || mine.request.season !== season || mine.searchController !== controller) return;
          skeleton(list, 4);
          list.insertBefore(el('div', { class: 'ff-hint', text: T('网络连接中断，正在重试…') }), list.firstChild);
          setTimeout(fetchSearch, 1200);
          return;
        }
        if (drawer && drawer.search === mine && drawer.view === 'search') {
          message(list, e.status ? e.message : T('网络连接中断，请检查 Jellyfin 服务后重试'), 'ff-error');
        }
      });
    }

    fetchSearch();
  }

  // ---------- 夸克网盘 ----------
  function runQuarkSearch(refresh) {
    var s = drawer.search;
    var list = s.list;
    if (s.searchController) s.searchController.abort();
    var controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
    s.searchController = controller;
    removeRail();
    if (s.packSlot) s.packSlot.innerHTML = '';
    skeleton(list, 4);
    list.insertBefore(el('div', { class: 'ff-hint', text: T('正在搜索夸克网盘分享…（第一次搜一个片名要几秒）') }), list.firstChild);
    var mine = s, season = s.request.season;
    var body = Object.assign({}, s.request, { refresh: !!refresh });
    api('POST', 'quark/search', body, { signal: controller ? controller.signal : undefined }).then(function (r) {
      if (!drawer || drawer.search !== mine || mine.mode !== 'quark' || mine.request.season !== season) return;
      mine.quark = r;
      renderQuark(r);
    }).catch(function (e) {
      if (e && e.name === 'AbortError') return;
      if (drawer && drawer.search === mine && mine.mode === 'quark') message(list, e.message, 'ff-error');
    });
  }

  function renderQuark(r) {
    var s = drawer.search;
    var list = s.list;
    list.innerHTML = '';
    if (!r.cookieSet) list.appendChild(el('div', { class: 'ff-note ff-error', text: T('还没有填夸克 Cookie：可以先看结果，保存前请在运行萤火虫的 Mac 上打开 设置 → 夸克网盘 填写') }));
    if (!r.links.length) {
      emptyState(list.appendChild(el('div')), 'search_off', T('没有找到夸克分享'), el('div', { class: 'ff-dim ff-small', text: T('可以点右上角刷新再试，或换一季') }));
      return;
    }
    list.appendChild(el('div', { class: 'ff-hint', text: T('共 {n} 个夸克分享，点"查看文件"确认内容后再保存。保存后由 AutoOrganizer 下载并整理', { n: r.links.length }) }));
    var box = list.appendChild(el('div', { class: 'ff-rlist' }));
    var looseShown = false;
    r.links.forEach(function (link, idx) {
      // 名字被打乱的排在后面，单独起个头提醒先看文件
      if (link.loose && !looseShown) {
        looseShown = true;
        box.appendChild(el('div', { class: 'ff-epgroup', text: T('下面的分享名字被打乱了（如"FK动z物z城"），只是大致对得上，请先查看文件确认') }));
      }
      box.appendChild(quarkCard(r, link, idx));
    });
  }

  function quarkCard(r, link, idx) {
    var panel = null;
    var btn = el('button', { class: 'ff-btn ff-ghost ff-dl-btn' }, [icon('folder_open'), el('span', { text: T('查看文件') })]);
    if (link.__saved) markSaved(btn);
    var card = el('div', { class: 'ff-qcard', style: 'animation-delay:' + Math.min(idx, 10) * 30 + 'ms' }, [
      el('div', { class: 'ff-rcard' }, [
        el('div', { class: 'ff-rmain' }, [
          el('div', { class: 'ff-rname', text: T.release(link.displayName) || link.title }),
          el('div', { class: 'ff-qraw ff-dim ff-small', text: link.title, title: link.title }),
          el('div', { class: 'ff-meta' }, (link.loose ? [el('span', { class: 'ff-chip ff-chip-warn', text: T('名字被打乱') })] : []).concat(chips(link.traits, false)).concat([
            link.postedAt ? el('span', { class: 'ff-dim', text: date(link.postedAt) }) : null,
          ])),
        ]),
        btn,
      ]),
    ]);
    btn.addEventListener('click', function () {
      if (link.__saved) return;
      if (panel) { panel.remove(); panel = null; btn.lastChild.textContent = T('查看文件'); return; }
      panel = card.appendChild(el('div', { class: 'ff-qpanel' }));
      btn.lastChild.textContent = T('收起');
      browse(panel, r, link, btn, [{ fid: '', name: link.title, junk: false }]);
    });
    return card;
  }

  // path：从分享第一层到当前文件夹，每层 { fid, name }
  function browse(panel, r, link, btn, path) {
    panel.innerHTML = '';
    panel.appendChild(el('div', { class: 'ff-dim ff-small', text: T('正在打开分享…') }));
    var here = path[path.length - 1];
    // 第一层以下的文件夹路径（服务端据此判断样片文件夹等）；所在文件夹已经算无用时，里面的全部算无用
    var rel = path.slice(1).map(function (p) { return p.name; }).join('/');
    var inJunk = path.some(function (p) { return p.junk; });
    api('GET', 'quark/share/' + encodeURIComponent(link.id) + (here.fid ? '?fid=' + encodeURIComponent(here.fid) + '&path=' + encodeURIComponent(rel) : '')).then(function (res) {
      if (!panel.isConnected) return;
      panel.innerHTML = '';
      if (path.length === 1 && res.title) path[0].name = res.title;
      var crumbs = el('div', { class: 'ff-qcrumbs' });
      path.forEach(function (p, i) {
        if (i) crumbs.appendChild(el('span', { class: 'ff-dim', text: '›' }));
        crumbs.appendChild(i === path.length - 1 ? el('span', { text: p.name }) : el('button', { class: 'ff-link-btn', text: p.name, onclick: function () { browse(panel, r, link, btn, path.slice(0, i + 1)); } }));
      });
      panel.appendChild(crumbs);
      var videos = 0, bytes = 0, junkCount = 0;
      var rows = el('div', { class: 'ff-qfiles' });
      res.entries.forEach(function (e) {
        var junk = inJunk || e.junk;
        var video = !e.isDir && /\.(mkv|mp4|ts|m2ts|avi|mov|wmv|flv|rmvb|iso|webm|m4v)$/i.test(e.name);
        if (junk) junkCount++;
        else { if (video) videos++; bytes += e.size || 0; }
        var row = el(e.isDir ? 'button' : 'div', { class: 'ff-qfile' + (e.isDir ? ' ff-qdir' : '') + (junk ? ' ff-qjunk' : ''), title: junk ? T('样片 / 广告 / 杂项文件，保存后会删掉') : '' }, [
          icon(e.isDir ? 'folder' : video ? 'movie' : 'description'),
          el('span', { class: 'ff-qname', text: e.name }),
          junk ? el('span', { class: 'ff-qtag', text: T('会删掉') }) : null,
          el('span', { class: 'ff-dim', text: e.isDir ? (e.items ? T('{n} 项', { n: e.items }) : '') : fileSize(e.size) }),
        ]);
        if (e.isDir) row.addEventListener('click', function () { browse(panel, r, link, btn, path.concat([{ fid: e.fid, name: e.name, junk: junk }])); });
        rows.appendChild(row);
      });
      if (!res.entries.length) rows.appendChild(el('div', { class: 'ff-dim ff-small', text: T('这个文件夹是空的') }));
      panel.appendChild(rows);
      var summary = [T('{n} 项', { n: res.entries.length }), videos ? T('{n} 个视频', { n: videos }) : null, bytes ? gb(bytes) : null,
        junkCount ? T('{n} 个无用文件保存后删掉', { n: junkCount }) : null].filter(Boolean).join(' · ');
      var save = el('button', { class: 'ff-btn' }, [icon('cloud_download'), el('span', { text: T('存到夸克') })]);
      save.addEventListener('click', function () {
        save.disabled = true; save.lastChild.textContent = T('保存中…');
        api('POST', 'quark/save', { id: link.id, query: r.query }).then(function (res2) {
          link.__saved = true;
          markSaved(btn);
          panel.remove();
          toast(res2.message || T('已存到夸克'), { label: T('查看下载任务'), run: showTasks });
          api('GET', 'tasks').then(function (tasks) { if (drawer) { drawer.cache.tasks = tasks; refreshTaskCount(); } }).catch(function () {});
        }).catch(function (e) {
          save.disabled = false; save.lastChild.textContent = T('存到夸克');
          toast(e.message, null, true);
        });
      });
      panel.appendChild(el('div', { class: 'ff-qfoot' }, [
        el('span', { class: 'ff-dim ff-small', text: summary + (path.length > 1 ? T('（当前文件夹）') : '') }),
        el('span', { class: 'ff-dim ff-small ff-qwhere', text: T('存进「来自：分享/{folder}」', { folder: r.folder || '' }) }),
        save,
      ]));
    }).catch(function (e) {
      if (!panel.isConnected) return;
      panel.innerHTML = '';
      panel.appendChild(el('div', { class: 'ff-msg ff-error', text: e.message }));
    });
  }

  // 小文件（图片、txt）用 KB / MB，免得都显示成 0.0 GB
  function fileSize(n) {
    if (!n) return '';
    if (n >= 1e9) return gb(n);
    return n >= 1e6 ? (n / 1048576).toFixed(n >= 1e8 ? 0 : 1) + ' MB' : Math.max(1, Math.round(n / 1024)) + ' KB';
  }

  function markSaved(btn) {
    btn.disabled = true;
    btn.classList.add('ff-sent');
    btn.replaceChild(icon('check'), btn.firstChild);
    btn.lastChild.textContent = T('已存到夸克');
  }

  // 版本标签：优选、分辨率、HDR、编码等
  function chips(t, preferred) {
    var main = resLabel(t.resolution);
    return [preferred ? el('span', { class: 'ff-chip ff-chip-pub', text: T('优选') }) : null, main ? el('span', { class: 'ff-chip ff-chip-hi', text: main }) : null]
      .concat([t.hdr, t.codec, t.mediaSource, t.audio, t.subtitles].filter(Boolean).map(function (c) { return el('span', { class: 'ff-chip', text: T.chip(c) }); }));
  }

  function renderReleases(r) {
    var s = drawer.search;
    var list = s.list;
    list.innerHTML = '';
    removeRail();
    if (s.packSlot) s.packSlot.innerHTML = '';
    if (r.plan && !r.plan.sources) {
      emptyState(list.appendChild(el('div')), 'travel_explore', T('还没有添加资源站点'), el('div', { class: 'ff-dim ff-small', text: T('萤火虫不内置资源站。请管理员在 控制台 → 插件 → 萤火虫 → 资源站点 里添加。') }));
      return;
    }
    if (r.plan) list.appendChild(planBar(r));
    if (r.sourceErrors) list.appendChild(el('div', { class: 'ff-note ff-error', text: T('部分资源源暂时不可用，结果可能不全，稍后可点右上角刷新') }));
    if (!r.releases.length) {
      emptyState(list.appendChild(el('div')), 'search_off', T('没有找到合适的资源'), el('div', { class: 'ff-dim ff-small', text: T('可以稍后刷新再试，或换一季') }));
      return;
    }

    // 电影：直接列出全部版本
    if (r.query.kind !== 'Series') {
      list.appendChild(el('div', { class: 'ff-hint', text: T('共 {n} 个版本', { n: r.releases.length }) + (r.fromCache ? T('（缓存结果，可点右上角刷新）') : '') }));
      var box = list.appendChild(el('div', { class: 'ff-rlist' }));
      r.releases.forEach(function (rel, idx) { box.appendChild(releaseCard(r, rel, idx)); });
      return;
    }

    // 剧集：按 整季 / 多集 / 单集 分开展示，季选择右侧的下拉框切换
    var groups = { full: [], multi: [], single: [] };
    r.releases.forEach(function (x) { groups[packType(x)].push(x); });
    var byEpisode = function (x, y) {
      var a = x.coverage, b = y.coverage;
      return (a.from || 0) - (b.from || 0) || ((a.to || 0) - (a.from || 0)) - ((b.to || 0) - (b.from || 0))
        || (y.preferred ? 1 : 0) - (x.preferred ? 1 : 0) || (x.demoted ? 1 : 0) - (y.demoted ? 1 : 0)
        || (y.traits.resolution || 0) - (x.traits.resolution || 0);
    };
    groups.multi.sort(byEpisode);
    groups.single.sort(byEpisode);
    if (!s.packTab || !groups[s.packTab].length) {
      s.packTab = ['full', 'multi', 'single'].filter(function (k) { return groups[k].length; })[0];
    }
    if (s.packSlot) {
      s.packSlot.innerHTML = '';
      s.packSlot.appendChild(packSelect(groups, s.packTab, function (key) { s.packTab = key; renderReleases(r); }));
    }
    var body = list.appendChild(el('div', { class: 'ff-rlist' }));

    if (s.packTab !== 'single') {
      groups[s.packTab].forEach(function (rel, idx) { body.appendChild(releaseCard(r, rel, idx)); });
      return;
    }

    // 单集：按集分组，右侧导航条悬停显示集数，点击跳到那一集
    var eps = [];
    var current = null;
    groups.single.forEach(function (rel, idx) {
      var e = episodesOf(rel)[0];
      if (!current || current.episode !== e) {
        current = { episode: e, count: 0, head: el('div', { class: 'ff-epgroup' }) };
        eps.push(current);
        body.appendChild(current.head);
      }
      current.count++;
      body.appendChild(releaseCard(r, rel, idx));
    });
    eps.forEach(function (g) { g.head.textContent = epLabel(g.episode) + ' · ' + T('{n} 个版本', { n: g.count }); });
    if (eps.length > 1) showRail(eps);
  }

  // 按什么类型搜的（决定请求哪些站点、用哪些关键词）；类型判断错了可以换一个重搜
  function planBar(r) {
    var s = drawer.search;
    var p = r.plan;
    var bar = el('div', { class: 'ff-planbar' }, [
      el('span', { class: 'ff-dim', text: T('按') }),
      el('span', { class: 'ff-plancat', text: T(p.categoryLabel) }),
      el('span', { class: 'ff-dim', text: T('搜索 · {s} 个站点 · {k} 个关键词', { s: p.sources, k: p.keywords }) + (p.noSiteForCategory ? T('（没有站点负责这个类型，用了全部站点）') : '') }),
    ]);
    var others = (r.categories || []).filter(function (c) { return c.key !== p.category; });
    if (others.length) {
      bar.appendChild(el('span', { class: 'ff-dim ff-planswitch', text: T('类型不对？换成') }));
      others.forEach(function (c) {
        bar.appendChild(el('button', { class: 'ff-fopt', text: T(c.label), onclick: function () {
          s.request.category = c.key;
          s.result = null;
          s.packTab = null;
          runSearch(false);
        } }));
      });
    }
    return bar;
  }

  var PACK_TYPES = [{ key: 'full', label: '整季' }, { key: 'multi', label: '多集' }, { key: 'single', label: '单集' }];

  // 完整的一季才算整季；覆盖两集以上但不完整的算多集（如 第01-06集）
  function packType(rel) {
    var c = rel.coverage;
    if (!c || c.fullSeason) return 'full';
    return episodesOf(rel).length > 1 ? 'multi' : 'single';
  }

  function epLabel(e) { return e == null ? T('集数未知') : T('第 {n} 集', { n: e < 10 ? '0' + e : e }); }

  function packSelect(groups, value, onChange) {
    var current = PACK_TYPES.filter(function (t) { return t.key === value; })[0];
    var menu = el('div', { class: 'ff-pmenu', role: 'listbox' });
    var wrap = el('div', { class: 'ff-pselect' });
    var btn = el('button', { class: 'ff-pbtn', 'aria-haspopup': 'listbox', onclick: function (e) { e.stopPropagation(); toggle(!wrap.classList.contains('ff-open')); } }, [
      el('span', { text: T(current.label) }),
      icon('expand_more', 'ff-pcaret'),
    ]);
    PACK_TYPES.forEach(function (t) {
      var n = groups[t.key].length;
      var opt = menu.appendChild(el('button', {
        class: 'ff-popt' + (t.key === value ? ' ff-on' : ''), role: 'option',
        onclick: function (e) { e.stopPropagation(); toggle(false); if (t.key !== value) onChange(t.key); },
      }, [el('span', { text: T(t.label) })]));
      opt.disabled = !n;
    });
    wrap.appendChild(btn);
    wrap.appendChild(menu);
    function outside(e) { if (!wrap.contains(e.target)) toggle(false); }
    function toggle(open) {
      wrap.classList.toggle('ff-open', open);
      if (open) document.addEventListener('click', outside, true); else document.removeEventListener('click', outside, true);
    }
    return wrap;
  }

  // 单集导航条：每集一条短横线，当前所在集高亮；悬停时在导航条里展开集数，点击滚动到该集
  function showRail(eps) {
    removeRail();
    var d = drawer;
    var rail = el('div', { class: 'ff-rail' });
    var marks = rail.appendChild(el('div', { class: 'ff-rail-marks' }));
    eps.forEach(function (g, i) {
      g.mark = marks.appendChild(el('button', { class: 'ff-rail-mark', title: epLabel(g.episode), onclick: function () { jump(i); } }, [
        el('span', { class: 'ff-rail-label', text: epLabel(g.episode) }),
        el('span', { class: 'ff-rail-dash' }),
      ]));
    });
    function jump(i) {
      var top = eps[i].head.getBoundingClientRect().top - d.body.getBoundingClientRect().top + d.body.scrollTop - 8;
      d.body.scrollTo({ top: top, behavior: 'smooth' });
    }
    function sync() {
      var edge = d.body.getBoundingClientRect().top + 24;
      var active = 0;
      eps.forEach(function (g, i) { if (g.head.getBoundingClientRect().top <= edge) active = i; });
      if (d.body.scrollTop + d.body.clientHeight >= d.body.scrollHeight - 2) active = eps.length - 1;
      eps.forEach(function (g, i) { g.mark.classList.toggle('ff-on', i === active); });
    }
    d.panel.appendChild(rail);
    d.body.classList.add('ff-has-rail');
    d.body.addEventListener('scroll', sync, { passive: true });
    d.rail = { el: rail, sync: sync };
    sync();
  }

  function removeRail() {
    var d = drawer;
    if (!d || !d.rail) return;
    d.body.removeEventListener('scroll', d.rail.sync);
    d.body.classList.remove('ff-has-rail');
    d.rail.el.remove();
    d.rail = null;
  }

  function episodesOf(rel) {
    var c = rel.coverage;
    if (!c) return [];
    if (c.episodes && c.episodes.length) return c.episodes;
    var list = [];
    if (c.from != null) for (var e = c.from; e <= (c.to || c.from); e++) list.push(e);
    return list;
  }

  function releaseCard(r, rel, idx) {
    var btn = el('button', { class: 'ff-btn ff-dl-btn' }, [icon('download'), el('span', { text: T('下载') })]);
    if (rel.__sent) markSent(btn);
    btn.addEventListener('click', function () {
      if (rel.__sent) return;
      btn.disabled = true; btn.lastChild.textContent = T('提交中…');
      api('POST', 'tasks', { query: r.query, releaseId: rel.id }).then(function (res) {
        rel.__sent = true;
        markSent(btn);
        toast(T('已交给迅雷'), { label: T('查看下载任务'), run: showTasks });
        api('GET', 'tasks').then(function (tasks) { if (drawer) { drawer.cache.tasks = tasks; refreshTaskCount(); } }).catch(function () {});
      }).catch(function (e) {
        btn.disabled = false; btn.lastChild.textContent = T('下载');
        toast(e.message, null, true);
      });
    });
    return el('div', { class: 'ff-rcard', style: 'animation-delay:' + Math.min(idx, 10) * 30 + 'ms' }, [
      el('div', { class: 'ff-rmain' }, [
        el('div', { class: 'ff-rname', text: T.release(rel.displayName) }),
        el('div', { class: 'ff-meta' }, chips(rel.traits, rel.preferred).concat([
          rel.fileCount > 1 ? el('span', { class: 'ff-dim', text: T('{n} 个文件', { n: rel.fileCount }) }) : null,
          el('span', { class: 'ff-dim', text: gb(rel.sizeBytes) }),
          el('span', { class: 'ff-dim', text: date(rel.createdAt) }),
        ])),
      ]),
      btn,
    ]);
  }

  function markSent(btn) {
    btn.disabled = true;
    btn.classList.add('ff-sent');
    btn.replaceChild(icon('check'), btn.firstChild);
    btn.lastChild.textContent = T('已交给迅雷');
  }

  // ---------- 下载任务 ----------
  var stateText = { Submitted: '等待迅雷开始', Downloading: '下载中', Stalled: '停滞', Archiving: '入库中', Done: '已入库', Failed: '失败' };
  var stateIcon = { Submitted: 'schedule', Downloading: 'downloading', Stalled: 'error_outline', Archiving: 'drive_file_move', Done: 'check_circle', Failed: 'cancel' };

  function showTasks() {
    openDrawer();
    var content = switchView('tasks', T('下载任务'), drawer.search ? drawer.search.label : 'FireFly');
    var list = el('div', { class: 'ff-tlist' });
    content.appendChild(list);
    var cards = {};
    if (drawer.cache.tasks) render(drawer.cache.tasks); else skeleton(list, 3);

    function load() {
      api('GET', 'tasks').then(function (tasks) {
        if (!drawer || drawer.view !== 'tasks') return;
        drawer.cache.tasks = tasks;
        refreshTaskCount();
        render(tasks);
      }).catch(function (e) { if (drawer && drawer.view === 'tasks') message(list, e.message, 'ff-error'); });
    }

    // 按任务 ID 原地更新卡片：进度条平滑前进，不整块重绘、不闪烁
    function render(tasks) {
      if (!tasks.length) { cards = {}; emptyState(list, 'cloud_download', T('还没有下载任务'), el('div', { class: 'ff-dim ff-small', text: T('在详情页点"下载"选一个版本，就会出现在这里') })); return; }
      if (list.querySelector('.ff-empty, .ff-skel, .ff-msg')) list.innerHTML = '';
      var seen = {};
      tasks.forEach(function (t, idx) {
        seen[t.id] = true;
        var c = cards[t.id] || (cards[t.id] = taskCard(t));
        updateTask(c, t);
        if (list.children[idx] !== c.node) list.insertBefore(c.node, list.children[idx] || null);
      });
      Object.keys(cards).forEach(function (id) {
        if (!seen[id]) { var n = cards[id].node; delete cards[id]; n.classList.add('ff-leave'); setTimeout(function () { n.remove(); }, 250); }
      });
    }

    function taskCard(t) {
      var q = t.query;
      var c = {};
      c.badge = el('span', { class: 'ff-state' });
      c.bar = el('div', { class: 'ff-progress-bar' });
      c.stats = el('span', { class: 'ff-dim' });
      c.speed = el('span', { class: 'ff-speed' });
      c.msg = el('div', { class: 'ff-tmsg' });
      c.remove = el('button', { class: 'ff-icon-btn ff-tremove', title: T('移除任务（不删除已下载的文件）'), 'aria-label': T('移除'), onclick: function () {
        // 宿主可以接管"取消下载"（独立版：删除迅雷已下载的部分）；返回 false 表示用户放弃
        var cancel = false;
        if (cancelHook() && isCancellable(c.t || t)) {
          if (!cancelHook()(c.t || t)) return;
          cancel = true;
        }
        c.node.classList.add('ff-leave');
        api('POST', 'tasks/' + t.id + '/dismiss' + (cancel ? '?cancel=true' : '')).then(load).catch(function (e) { c.node.classList.remove('ff-leave'); toast(e.message, null, true); });
      } }, [icon('close')]);
      c.node = el('div', { class: 'ff-tcard' }, [
        el('div', { class: 'ff-thead' }, [
          el('div', { class: 'ff-tname', text: q.title + (q.year ? ' (' + q.year + ')' : ''), title: T.release(t.displayName) || '' }),
          q.season ? el('span', { class: 'ff-chip', text: T('第 {n} 季', { n: q.season }) }) : null,
          c.remove,
        ]),
        el('div', { class: 'ff-trow' }, [c.badge, c.stats, c.speed]),
        el('div', { class: 'ff-progress' }, [c.bar]),
        c.msg,
      ]);
      return c;
    }

    function cancelHook() { return window.FireFlyApp && window.FireFlyApp.cancelDownload; }
    function isCancellable(t) { return t.state === 'Submitted' || t.state === 'Downloading' || t.state === 'Stalled'; }

    function updateTask(c, t) {
      c.t = t;
      if (t.downloader === 'quark') {
        c.node.className = 'ff-tcard ff-done ff-tquark';
        c.badge.innerHTML = '';
        c.badge.appendChild(icon('cloud_done'));
        c.badge.appendChild(document.createTextNode(T('已存到夸克')));
        c.stats.textContent = t.bytesTotal ? gb(t.bytesTotal) : '';
        c.speed.textContent = '';
        c.bar.style.width = '100%';
        c.msg.textContent = T.server(t.message) || '';
        c.msg.style.display = t.message ? '' : 'none';
        c.remove.title = T('从列表里移除（不影响夸克网盘里的文件）');
        c.remove.style.visibility = '';
        return;
      }
      c.remove.title = cancelHook() && isCancellable(t) ? T('取消下载并删除已下载的部分') : T('移除任务（不删除已下载的文件）');
      var pct = t.state === 'Done' ? 100 : t.bytesTotal ? Math.min(100, Math.floor(t.bytesDone * 100 / t.bytesTotal)) : 0;
      c.node.className = 'ff-tcard ff-' + t.state.toLowerCase();
      c.badge.innerHTML = '';
      c.badge.appendChild(icon(stateIcon[t.state] || 'info'));
      c.badge.appendChild(document.createTextNode(stateText[t.state] ? T(stateText[t.state]) : t.state));
      c.stats.textContent = t.state === 'Done' ? gb(t.bytesTotal) : gb(t.bytesDone) + ' / ' + gb(t.bytesTotal) + ' · ' + pct + '%';
      c.speed.textContent = t.state === 'Downloading' ? speed(t.speedBps) : '';
      c.bar.style.width = pct + '%';
      c.msg.textContent = T.server(t.message) || '';
      c.msg.style.display = t.message ? '' : 'none';
      c.remove.style.visibility = t.state === 'Archiving' ? 'hidden' : '';
    }

    load();
    pollTimer = setInterval(load, 5000);
  }

  // ---------- 热门榜单（整页） ----------

  F.drawerOpen = function () { return !!drawer; };
  F.emptyState = emptyState;
  F.icon = icon;
  F.message = message;
  F.openSearch = openSearch;
  F.showTasks = showTasks;
  F.toast = toast;
})();
