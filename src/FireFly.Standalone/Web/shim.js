/* 萤火虫独立版适配层：在插件前端（firefly*.js）和配置页之前加载。
   提供插件前端用到的 Jellyfin 网页对象的替身（window.ApiClient / window.Dashboard），
   并做几处独立版的调整：Material 图标换成内置 SVG、界面文案里的 Jellyfin 改成萤火虫、
   榜单页不能关闭（它就是首页）、"已在库"跳到 Emby。 */
(function () {
  'use strict';
  window.FireFlyStandalone = true;

  // ---------- 接口 ----------
  function request(method, url, body) {
    return fetch(url, {
      method: method,
      credentials: 'same-origin',
      headers: body === undefined ? {} : { 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : (typeof body === 'string' ? body : JSON.stringify(body)),
    }).then(function (res) {
      if (res.status === 401) { location.href = '/login?next=' + encodeURIComponent(location.pathname); throw new Error('需要登录'); }
      return res.text().then(function (text) {
        var data = null;
        try { data = text ? JSON.parse(text) : null; } catch (e) { data = text; }
        if (!res.ok) { var err = new Error(data && data.error ? data.error : '请求失败 ' + res.status); err.status = res.status; err.data = data; throw err; }
        return data;
      });
    });
  }

  function absolute(path) { return '/' + String(path || '').replace(/^\/+/, ''); }

  window.ApiClient = {
    getUrl: absolute,
    accessToken: function () { return ''; },
    serverId: function () { return 'firefly'; },
    getCurrentUserId: function () { return 'admin'; },
    // 能打开页面就说明有权限（本机或已登录），按管理员处理
    getCurrentUser: function () { return Promise.resolve({ Id: 'admin', Policy: { IsAdministrator: true } }); },
    getItem: function () { return Promise.reject(new Error('独立版没有 Jellyfin 条目')); },
    ajax: function (o) { return request(o.type || 'GET', o.url, o.data); },
    getPluginConfiguration: function () { return request('GET', '/FireFly/host/config'); },
    updatePluginConfiguration: function (id, config) { return request('POST', '/FireFly/host/config', config); },
  };

  window.FireFlyHost = { request: request };

  // ---------- 提示 ----------
  function toast(text, bad) {
    var old = document.querySelector('.ffs-toast');
    if (old) old.remove();
    var node = document.createElement('div');
    node.className = 'ffs-toast' + (bad ? ' ffs-toast-bad' : '');
    node.textContent = text;
    document.body.appendChild(node);
    setTimeout(function () { node.remove(); }, 3200);
  }
  window.FireFlyHost.toast = toast;

  var loading = 0;
  function setLoading(on) {
    loading = Math.max(0, loading + (on ? 1 : -1));
    document.documentElement.classList.toggle('ffs-busy', loading > 0);
  }

  window.Dashboard = {
    alert: function (o) { window.alert(typeof o === 'string' ? o : (o && (o.message || o.text)) || ''); },
    showLoadingMsg: function () { setLoading(true); },
    hideLoadingMsg: function () { setLoading(false); },
    processPluginConfigurationUpdateResult: function () { setLoading(false); toast('已保存'); },
  };

  // ---------- 文案：插件里说"Jellyfin"的地方，独立版指的是萤火虫服务；"控制台 → 插件 → 萤火虫"换成"设置" ----------
  var DASHBOARD_PATH = /(控制台|Dashboard|ダッシュボード|대시보드) → (插件|外掛程式|Plugins|プラグイン|플러그인) → (FireFly|萤火虫|螢火蟲)/g;
  var SETTINGS_WORD = { 'zh-CN': '设置', 'zh-TW': '設定', 'zh-HK': '設定', 'en-US': 'Settings', 'ja-JP': '設定', 'ko-KR': '설정' };
  function patchI18n() {
    var I = window.FireFlyI18n;
    if (!I || I.ffsPatched) return;
    I.ffsPatched = true;
    ['t', 'server'].forEach(function (k) {
      var original = I[k];
      if (typeof original !== 'function') return;
      I[k] = function () {
        var out = original.apply(I, arguments);
        if (typeof out !== 'string') return out;
        var settings = SETTINGS_WORD[I.language && I.language()] || '设置';
        return out.replace(DASHBOARD_PATH, settings).replace(/Jellyfin|萤火虫|螢火蟲|FireFly/g, 'Media Scout');
      };
    });
  }

  // ---------- 图标：插件依赖 Jellyfin 自带的 Material Icons 字体，这里换成内置 SVG（不依赖外网字体） ----------
  var ICONS = {
    chevron_left: 'M15.41 7.41 14 6l-6 6 6 6 1.41-1.41L10.83 12z',
    chevron_right: 'M10 6 8.59 7.41 13.17 12l-4.58 4.59L10 18l6-6z',
    close: 'M19 6.41 17.59 5 12 10.59 6.41 5 5 6.41 10.59 12 5 17.59 6.41 19 12 13.41 17.59 19 19 17.59 13.41 12z',
    expand_more: 'M16.59 8.59 12 13.17 7.41 8.59 6 10l6 6 6-6z',
    expand_less: 'M12 8l-6 6 1.41 1.41L12 10.83l4.59 4.58L18 14z',
    refresh: 'M17.65 6.35A7.958 7.958 0 0 0 12 4c-4.42 0-7.99 3.58-7.99 8s3.57 8 7.99 8c3.73 0 6.84-2.55 7.73-6h-2.08A5.99 5.99 0 0 1 12 18c-3.31 0-6-2.69-6-6s2.69-6 6-6c1.66 0 3.14.69 4.22 1.78L13 11h7V4l-2.35 2.35z',
    search: 'M15.5 14h-.79l-.28-.27A6.471 6.471 0 0 0 16 9.5 6.5 6.5 0 1 0 9.5 16c1.61 0 3.09-.59 4.23-1.57l.27.28v.79l5 4.99L20.49 19l-4.99-5zm-6 0C7.01 14 5 11.99 5 9.5S7.01 5 9.5 5 14 7.01 14 9.5 11.99 14 9.5 14z',
    download: 'M5 20h14v-2H5v2zM19 9h-4V3H9v6H5l7 7 7-7z',
    cloud_download: 'M19.35 10.04A7.49 7.49 0 0 0 12 4C9.11 4 6.6 5.64 5.35 8.04A5.994 5.994 0 0 0 0 14c0 3.31 2.69 6 6 6h13c2.76 0 5-2.24 5-5 0-2.64-2.05-4.78-4.65-4.96zM17 13l-5 5-5-5h3V9h4v4h3z',
    event: 'M17 12h-5v5h5v-5zM16 1v2H8V1H6v2H5c-1.11 0-1.99.9-1.99 2L3 19a2 2 0 0 0 2 2h14c1.1 0 2-.9 2-2V5c0-1.1-.9-2-2-2h-1V1h-2zm3 18H5V8h14v11z',
    local_fire_department: 'M12 12.9l-2.13 2.09C9.31 15.55 9 16.28 9 17.06 9 18.68 10.35 20 12 20s3-1.32 3-2.94c0-.78-.31-1.52-.87-2.07L12 12.9zM16 6l-.44.55C14.38 8.02 12 7.19 12 5.3V2S4 6 4 13c0 2.92 1.56 5.47 3.89 6.86-.56-.79-.89-1.76-.89-2.8 0-1.32.52-2.56 1.47-3.5L12 10.1l3.53 3.47c.95.93 1.47 2.17 1.47 3.5 0 1.02-.31 1.96-.85 2.75 1.89-1.15 3.29-3.06 3.71-5.3.66-3.55-1.08-6.9-3.86-8.52z',
    check_circle: 'M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm-2 15-5-5 1.41-1.41L10 14.17l7.59-7.59L19 8l-9 9z',
    error: 'M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm1 15h-2v-2h2v2zm0-4h-2V7h2v6z',
    delete: 'M6 19c0 1.1.9 2 2 2h8c1.1 0 2-.9 2-2V7H6v12zM19 4h-3.5l-1-1h-5l-1 1H5v2h14V4z',
    play_arrow: 'M8 5v14l11-7z',
    check: 'M9 16.17 4.83 12l-1.42 1.41L9 19 21 7l-1.41-1.41z',
    bolt: 'M11 21h-1l1-7H7.5c-.58 0-.57-.32-.38-.66.19-.34.05-.08.07-.12C8.48 10.94 10.42 7.54 13 3h1l-1 7h3.5c.49 0 .56.33.47.51l-.07.15C12.96 17.55 11 21 11 21z',
    cloud: 'M19.35 10.04A7.49 7.49 0 0 0 12 4C9.11 4 6.6 5.64 5.35 8.04A5.994 5.994 0 0 0 0 14c0 3.31 2.69 6 6 6h13c2.76 0 5-2.24 5-5 0-2.64-2.05-4.78-4.65-4.96z',
    cloud_done: 'M19.35 10.04A7.49 7.49 0 0 0 12 4C9.11 4 6.6 5.64 5.35 8.04A5.994 5.994 0 0 0 0 14c0 3.31 2.69 6 6 6h13c2.76 0 5-2.24 5-5 0-2.64-2.05-4.78-4.65-4.96zM10 17l-3.5-3.5 1.41-1.41L10 14.17 15.18 9l1.41 1.41L10 17z',
    folder: 'M10 4H4c-1.1 0-1.99.9-1.99 2L2 18c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V8c0-1.1-.9-2-2-2h-8l-2-2z',
    folder_open: 'M20 6h-8l-2-2H4c-1.1 0-1.99.9-1.99 2L2 18c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V8c0-1.1-.9-2-2-2zm0 12H4V8h16v10z',
    movie: 'M18 4l2 4h-3l-2-4h-2l2 4h-3l-2-4H8l2 4H7L5 4H4c-1.1 0-1.99.9-1.99 2L2 18c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V4h-4z',
    description: 'M14 2H6c-1.1 0-1.99.9-1.99 2L4 20c0 1.1.89 2 1.99 2H18c1.1 0 2-.9 2-2V8l-6-6zm2 16H8v-2h8v2zm0-4H8v-2h8v2zm-3-5V3.5L18.5 9H13z',
    favorite: 'M12 21.35l-1.45-1.32C5.4 15.36 2 12.28 2 8.5 2 5.42 4.42 3 7.5 3c1.74 0 3.41.81 4.5 2.09C13.09 3.81 14.76 3 16.5 3 19.58 3 22 5.42 22 8.5c0 3.78-3.4 6.86-8.55 11.54L12 21.35z',
    favorite_border: 'M16.5 3c-1.74 0-3.41.81-4.5 2.09C10.91 3.81 9.24 3 7.5 3 4.42 3 2 5.42 2 8.5c0 3.78 3.4 6.86 8.55 11.54L12 21.35l1.45-1.32C18.6 15.36 22 12.28 22 8.5 22 5.42 19.58 3 16.5 3zm-4.4 15.55-.1.1-.1-.1C7.14 14.24 4 11.39 4 8.5 4 6.5 5.5 5 7.5 5c1.54 0 3.04.99 3.57 2.36h1.87C13.46 5.99 14.96 5 16.5 5c2 0 3.5 1.5 3.5 3.5 0 2.89-3.14 5.74-7.9 10.05z',
    settings: 'M19.14 12.94c.04-.3.06-.61.06-.94 0-.32-.02-.64-.07-.94l2.03-1.58a.49.49 0 0 0 .12-.61l-1.92-3.32a.488.488 0 0 0-.59-.22l-2.39.96c-.5-.38-1.03-.7-1.62-.94l-.36-2.54a.484.484 0 0 0-.48-.41h-3.84c-.24 0-.43.17-.47.41l-.36 2.54c-.59.24-1.13.57-1.62.94l-2.39-.96c-.22-.08-.47 0-.59.22L2.74 8.87c-.12.21-.08.47.12.61l2.03 1.58c-.05.3-.09.63-.09.94s.02.64.07.94l-2.03 1.58a.49.49 0 0 0-.12.61l1.92 3.32c.12.22.37.29.59.22l2.39-.96c.5.38 1.03.7 1.62.94l.36 2.54c.05.24.24.41.48.41h3.84c.24 0 .44-.17.47-.41l.36-2.54c.59-.24 1.13-.56 1.62-.94l2.39.96c.22.08.47 0 .59-.22l1.92-3.32c.12-.22.07-.47-.12-.61l-2.01-1.58zM12 15.6c-1.98 0-3.6-1.62-3.6-3.6s1.62-3.6 3.6-3.6 3.6 1.62 3.6 3.6-1.62 3.6-3.6 3.6z',
  };

  function svgIcon(name) {
    var path = ICONS[name];
    if (!path) return null;
    return '<svg viewBox="0 0 24 24" width="1em" height="1em" fill="currentColor" aria-hidden="true"><path d="' + path + '"/></svg>';
  }
  window.FireFlyHost.svgIcon = svgIcon;

  function swapIcons(root) {
    var nodes = (root || document).querySelectorAll('.material-icons:not([data-ffs-icon])');
    Array.prototype.forEach.call(nodes, function (node) {
      var name = (node.textContent || '').trim();
      var svg = svgIcon(name);
      if (!svg) return;
      node.setAttribute('data-ffs-icon', name);
      node.innerHTML = svg;
    });
  }

  function isLocalHost() { return /^(localhost|127\.0\.0\.1|\[::1\])$/.test(location.hostname); }

  // ---------- 榜单页就是首页：关掉后立即重新打开，右上角的 ✕ 换成"设置" ----------
  function adjustPage() {
    var head = document.querySelector('.ff-page-head');
    if (head && !head.querySelector('.ffs-settings')) {
      Array.prototype.forEach.call(head.querySelectorAll('button'), function (b) {
        if (b.textContent.trim() === '✕') b.remove();
      });
      // 标题左边加"首页"
      var title = head.querySelector('.ff-title');
      if (title && !head.querySelector('.ffs-home-link')) {
        var home = document.createElement('a');
        home.className = 'ff-btn ff-ghost ffs-home-link';
        home.href = '/';
        home.textContent = '首页';
        head.insertBefore(home, title);
      }
      // 设置只能在这台 Mac 上改，远程访问时不显示齿轮
      if (!isLocalHost()) return;
      var a = document.createElement('a');
      a.className = 'ff-btn ff-ghost ff-icon-only ffs-settings';
      a.href = '/settings';
      a.title = '设置';
      a.setAttribute('aria-label', '设置');
      a.innerHTML = svgIcon('settings');
      head.appendChild(a);
    }
  }

  var reopenTimer = null;
  function watch() {
    swapIcons(document);
    var F = window.FireFlyApp;
    if (!document.body.classList.contains('ffs-home') || !F || !F.openHot) return;
    if (!document.querySelector('.ff-page')) {
      clearTimeout(reopenTimer);
      reopenTimer = setTimeout(function () { if (!document.querySelector('.ff-page')) F.enter(); }, 30);
    } else {
      adjustPage();
    }
  }

  // 下载中点 ✕：确认后取消，并删除迅雷已经下载的部分（迅雷里的任务会停在"资源连接中"，不再下载）
  function cancelDownload(task) {
    var name = (task && (task.displayName || (task.query && task.query.title))) || '';
    var question = '取消下载' + (name ? '「' + name + '」' : '') + '，并删除已下载的部分？';
    if (task && task.downloader === 'qbittorrent') return window.confirm(question);
    return window.confirm(question + '\n\n' +
      '迅雷没有接口可以删除任务：文件删掉后，迅雷里的这条任务会停在"资源连接中"、不再下载，有空时在迅雷里把它删掉即可。');
  }

  // "已在库"：在新标签页打开 Emby 里的这一条。Emby 地址写的是 localhost 时换成当前访问的主机名
  function openLibraryItem(meta) {
    var url = meta && meta.libraryItemUrl;
    if (!url) { toast('没有配置 Emby，无法跳转', true); return; }
    try {
      var u = new URL(url);
      if (/^(localhost|127\.0\.0\.1|\[::1\])$/.test(u.hostname) && location.hostname !== u.hostname) {
        u.hostname = location.hostname;
        url = u.toString();
      }
    } catch (e) { /* 原样打开 */ }
    window.open(url, '_blank', 'noopener');
  }

  // 配置页的 <input is="emby-input" label="…">：Jellyfin 的网页组件会把 label 属性变成标签，这里照做
  function upgradeEmbyFields() {
    var nodes = document.querySelectorAll('input[is="emby-input"][label], select[is="emby-select"][label], textarea[is="emby-textarea"][label]');
    Array.prototype.forEach.call(nodes, function (node) {
      if (node.dataset.ffsLabeled) return;
      node.dataset.ffsLabeled = '1';
      if (!node.id) return;
      var label = document.createElement('label');
      label.className = 'ffs-label';
      label.htmlFor = node.id;
      label.textContent = node.getAttribute('label');
      node.parentNode.insertBefore(label, node);
    });
  }

  document.addEventListener('DOMContentLoaded', function () {
    patchI18n();
    upgradeEmbyFields();
    var F = window.FireFlyApp;
    if (F) {
      F.openLibraryItem = openLibraryItem;
      F.cancelDownload = cancelDownload;
      F.quark = true;
    }
    new MutationObserver(watch).observe(document.body, { childList: true, subtree: true });
    watch();
  });
  // i18n 脚本在本文件之后加载，等它加载完再改
  document.addEventListener('readystatechange', patchI18n);
})();
