document.addEventListener('DOMContentLoaded', function () {
    // Theme toggle
    var themeToggle = document.getElementById('themeToggle');
    var themeIcon = document.getElementById('themeIcon');
    var savedTheme = localStorage.getItem('theme') || 'light';

    function applyTheme(theme) {
        // 改动说明（v1.31.1）：同步 BS5.3 原生 data-bs-theme——全组件（alert/list-group/
        // dropdown/form-control/bg-light 徽章等）随主题自动换底，根治深色下白底残留
        document.documentElement.setAttribute('data-bs-theme', theme === 'dark' ? 'dark' : 'light');
        if (theme === 'dark') {
            document.body.classList.add('dark-theme');
            if (themeIcon) { themeIcon.className = 'fas fa-sun'; }
        } else {
            document.body.classList.remove('dark-theme');
            if (themeIcon) { themeIcon.className = 'fas fa-moon'; }
        }
    }

    applyTheme(savedTheme);

    if (themeToggle) {
        themeToggle.addEventListener('click', function () {
            var isDark = document.body.classList.contains('dark-theme');
            var newTheme = isDark ? 'light' : 'dark';
            localStorage.setItem('theme', newTheme);
            applyTheme(newTheme);
        });
    }

    // Sidebar toggle
    var toggle = document.getElementById('sidebarToggle');
    var sidebar = document.getElementById('sidebar');
    var overlay = document.getElementById('sidebarOverlay');
    var mainContent = document.querySelector('.main-content');
    if (toggle) {
        toggle.addEventListener('click', function () {
            if (window.innerWidth <= 768) {
                sidebar.classList.toggle('open');
                overlay.classList.toggle('show');
            } else {
                sidebar.classList.toggle('collapsed');
                if (mainContent) mainContent.classList.toggle('expanded');
            }
        });
    }
    if (overlay) {
        overlay.addEventListener('click', function () {
            sidebar.classList.remove('open');
            overlay.classList.remove('show');
        });
    }

    // Sub-menu toggle
    document.querySelectorAll('.toggle-sub').forEach(function (el) {
        el.addEventListener('click', function (e) {
            e.preventDefault();
            var li = this.closest('.has-sub');
            var target = document.getElementById(this.dataset.target);
            if (!target) return;
            var isOpen = li.classList.contains('open');
            // close others
            document.querySelectorAll('.has-sub.open').forEach(function (other) {
                if (other !== li) {
                    other.classList.remove('open');
                    var otherMenu = other.querySelector('.sub-menu');
                    if (otherMenu) otherMenu.classList.remove('show');
                }
            });
            li.classList.toggle('open', !isOpen);
            target.classList.toggle('show', !isOpen);
        });
    });

    // Highlight active nav
    var path = location.pathname.toLowerCase();
    var search = location.search.toLowerCase();
    // 改动说明（2026-12-09）：改为「最长前缀匹配 + 唯一激活」。原 startsWith 逻辑会让
    // /Sync（ETL 同步，Index）吞掉 /Sync/ImportInventory、/Sync/Crawler 等子页，多个菜单同时高亮。
    // 现在收集所有命中项，只激活 href 最具体（最长）的那一个；同长度才同时激活。
    var candidates = [];
    document.querySelectorAll('.sidebar-nav .nav-link[data-page]').forEach(function (a) {
        var href = a.getAttribute('href');
        if (!href) return;
        var parts = href.toLowerCase().split('?');
        var hPath = parts[0];
        var hQuery = parts.length > 1 ? '?' + parts[1] : '';
        var match = false;
        if (hQuery) {
            // 带查询参数的子项（映射/审计日志等），精确匹配 path+query
            match = (path + search === hPath + hQuery);
        } else {
            // 精确匹配，或当前路径落在该菜单的子路径下（加 '/' 边界，避免 /sync 误配 /sync-other）
            match = (path === hPath) || (hPath !== '/' && path.indexOf(hPath + '/') === 0);
        }
        if (match) candidates.push({ a: a, len: hPath.length + hQuery.length });
    });
    if (candidates.length) {
        candidates.sort(function (x, y) { return y.len - x.len; });
        var top = candidates[0].len;
        candidates.forEach(function (c) {
            if (c.len !== top) return;
            c.a.classList.add('active');
            var subMenu = c.a.closest('.sub-menu');
            if (subMenu) {
                subMenu.classList.add('show');
                var parent = subMenu.closest('.has-sub');
                if (parent) parent.classList.add('open');
            }
        });
    }

    // Service status
    var statusEl = document.getElementById('serviceStatus');
    if (statusEl) {
        fetch('/Home/Status')
            .then(function (r) { return r.json(); })
            .then(function (data) {
                var html = '';
                for (var key in data) {
                    var s = data[key];
                    var cls = s.available ? 'online' : 'offline';
                    html += '<span class="service-item"><span class="service-dot ' + cls + '"></span>' + key + '</span>';
                }
                statusEl.innerHTML = html;
            })
            .catch(function () {
                statusEl.innerHTML = '<span class="service-item"><span class="service-dot offline"></span>服务不可用</span>';
            });
    }
});

// 改动说明（2026-11-30 安全加固）：全局自动附加防伪令牌（MVC 全局 AutoValidateAntiforgeryToken）
(function () {
    var input = document.querySelector('input[name="__RequestVerificationToken"]');
    var token = input && input.value;
    if (!token) return;

    if (window.jQuery) {
        jQuery.ajaxSetup({ headers: { 'RequestVerificationToken': token } });
    }

    var originalFetch = window.fetch;
    if (originalFetch) {
        window.fetch = function (input, init) {
            init = init || {};
            var method = (init.method || (input && input.method) || 'GET').toUpperCase();
            if (method !== 'GET' && method !== 'HEAD') {
                var headers = new Headers(init.headers || {});
                if (!headers.has('RequestVerificationToken')) headers.set('RequestVerificationToken', token);
                init.headers = headers;
            }
            return originalFetch.call(this, input, init);
        };
    }
})();