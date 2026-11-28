define(["emby-button", "emby-input", "emby-checkbox"], function () {
    "use strict";

    var pluginId = "b64f5ba4-1d10-4af8-9352-cd0d4ed936c1";

    function numberValue(page, id, fallback) {
        var value = parseInt(page.querySelector(id).value, 10);
        return isNaN(value) ? fallback : value;
    }

    function splitValues(value) {
        return (value || "").split(/[,;\r\n]+/).map(function (part) {
            return part.trim();
        }).filter(function (part) {
            return part.length > 0;
        });
    }

    function getVirtualFolders() {
        if (typeof ApiClient.getVirtualFolders === "function") {
            return ApiClient.getVirtualFolders();
        }

        return ApiClient.getJSON(ApiClient.getUrl("Library/VirtualFolders"));
    }

    function updatePickerTheme(picker) {
        var parent = picker.parentElement;
        while (parent) {
            var color = window.getComputedStyle(parent).backgroundColor;
            if (/^rgb\(/.test(color) || /^rgba\(.*,[ ]*1\)$/.test(color)) {
                picker.style.setProperty("--ea-picker-bg", color);
                return;
            }
            parent = parent.parentElement;
        }
        var dark = window.matchMedia && window.matchMedia("(prefers-color-scheme: dark)").matches;
        picker.style.setProperty("--ea-picker-bg", dark ? "#242424" : "#f5f5f5");
    }

    function updateLibrarySummary(page, containerId) {
        var container = page.querySelector("#" + containerId);
        var summary = page.querySelector("#" + containerId + "Summary");
        var checked = Array.prototype.slice.call(container.querySelectorAll("input:checked"));
        var names = checked.map(function (checkbox) { return checkbox.getAttribute("data-name"); });
        summary.textContent = checked.length ? names.join("、") : "请选择媒体库";
        summary.title = checked.length ? names.join("、") : "未选择媒体库";
        if (containerId === "TargetLibraries") {
            Array.prototype.forEach.call(container.querySelectorAll("label"), function (row) {
                var input = row.querySelector("input"), badge = row.querySelector(".libraryPolicy");
                if (badge) badge.textContent = input.checked ? "元数据/封面临时放行 · 媒体信息追更" : "保持阻止 · 神医追更";
            });
            var blocked = Array.prototype.slice.call(container.querySelectorAll("input:not(:checked)"))
                .map(function (input) { return input.getAttribute("data-name"); });
            page.querySelector("#BlockedLibrariesSummary").textContent = blocked.length ?
                "保持阻止（排队、重试也不放行），主动运行神医追更：" + blocked.join("、") : "全部库仅图片阶段临时放行；所有媒体信息仍走神医追更。";
            if (!checked.length) summary.textContent = "全部媒体库保持阻止（包括排队和重试），主动交给神医原生追更处理";
        }
    }

    function renderLibraries(page, result, selected, names, containerId, checkboxClass) {
        var container = page.querySelector("#" + containerId);
        var folders = (result && result.Items) || result || [];
        var selectedIds = splitValues(selected);
        var legacyNames = splitValues(names);
        container.innerHTML = "";

        folders.slice().sort(function (left, right) { return (left.Name || "").localeCompare(right.Name || "", "zh-CN"); }).forEach(function (folder) {
            var id = String(folder.ItemId || folder.Id || "");
            if (!id) {
                return;
            }

            var row = document.createElement("label");

            var checkbox = document.createElement("input");
            checkbox.type = "checkbox";
            checkbox.className = checkboxClass;
            checkbox.value = id;
            checkbox.setAttribute("data-name", folder.Name || id);
            checkbox.checked = selectedIds.indexOf(id) !== -1 ||
                (selectedIds.length === 0 && legacyNames.indexOf(folder.Name || "") !== -1);
            checkbox.addEventListener("change", function () { updateLibrarySummary(page, containerId); });

            var name = document.createElement("span");
            name.textContent = folder.Name || id;
            row.appendChild(checkbox);
            row.appendChild(name);
            if (containerId === "TargetLibraries") {
                var badge = document.createElement("small");
                badge.className = "libraryPolicy";
                row.appendChild(badge);
            }
            container.appendChild(row);
        });

        updateLibrarySummary(page, containerId);
        if (folders.length === 0) container.textContent = "没有读取到媒体库。";
    }

    return function (page) {
        var posterOffset = 0, posterTimer = null, posterVisible = false, posterScanId = null, posterBusy = false;
        function posterState(value) { return ({Idle:"尚未扫描",Scanning:"正在扫描",Executing:"正在执行",Completed:"已完成",Ready:"可执行",Review:"待确认截图",NoPoster:"未找到正式海报",Repaired:"已修复",Failed:"失败",Skipped:"已跳过",Uncertain:"结果待核实",Interrupted:"已中断",Cancelled:"已停止",Applying:"正在替换"})[value] || value || "未知"; }
        function posterRender(report) {
            posterScanId = report.ScanId;
            posterBusy = report.State === "Scanning" || report.State === "Executing";
            page.querySelector("#PosterRepairStatus").textContent = posterState(report.State) + " · 已检查 " + report.Scanned + " · 无TMDB " + report.NoTmdb + " · 跳过 " + report.Skipped + " · 修复 " + report.Repaired + " · 失败 " + report.Failed + "。" + (report.Message || "");
            ["Scan", "Execute", "Save"].forEach(function (id) { page.querySelector("#PosterRepair" + id).disabled = posterBusy; });
            page.querySelector("#PosterRepairCancel").disabled = !posterBusy;
            page.querySelector("#PosterRepairPrevious").disabled = posterOffset === 0 || posterBusy;
            page.querySelector("#PosterRepairNext").disabled = posterOffset + 100 >= report.TotalRows || posterBusy;
            page.querySelector("#PosterRepairPage").textContent = (Math.floor(posterOffset / 100) + 1) + " / " + Math.max(1, Math.ceil(report.TotalRows / 100));
            var body = page.querySelector("#PosterRepairRows"); body.textContent = "";
            (report.Rows || []).forEach(function (item) {
                var row = document.createElement("tr"), select = document.createElement("td"), check = document.createElement("input");
                check.type = "checkbox"; check.className = "posterRepairItem"; check.value = String(item.ItemId);
                check.disabled = posterBusy || ["Ready", "Review"].indexOf(item.Status) < 0;
                check.setAttribute("data-review", item.Confirmed ? "false" : "true");
                var label = document.createElement("label"); label.appendChild(check); label.appendChild(document.createTextNode(item.Confirmed ? " 执行" : " 我已查看，确认是截图并替换")); select.appendChild(label); row.appendChild(select);
                var name = document.createElement("td"); name.textContent = item.LibraryName + " / " + item.Name + " · TMDB " + item.TmdbId; row.appendChild(name);
                [typeof ApiClient.getImageUrl === "function" ? ApiClient.getImageUrl(String(item.ItemId), {type:"Primary",maxWidth:160}) : null, item.PosterUrl].forEach(function (url) {
                    var cell = document.createElement("td");
                    if (url) { var img = document.createElement("img"); img.src = url; img.alt = "海报预览"; img.loading = "lazy"; img.style.maxWidth = "110px"; img.style.maxHeight = "165px"; cell.appendChild(img); }
                    else cell.textContent = "执行前搜索";
                    row.appendChild(cell);
                });
                var reason = document.createElement("td"); reason.textContent = posterState(item.Status) + " · " + item.Evidence + (item.Reason ? " · " + item.Reason : ""); row.appendChild(reason); body.appendChild(row);
            });
        }
        function posterError(error) { page.querySelector("#PosterRepairStatus").textContent = "操作失败：" + healthError(error); }
        function posterLoad() {
            if (!posterVisible) return;
            if (posterTimer) clearTimeout(posterTimer);
            return ApiClient.getJSON(ApiClient.getUrl("EmbyAutoAllow/PosterRepair/Status", {StartIndex:posterOffset, Limit:100})).then(function (report) {
                if (!posterVisible) return;
                posterRender(report);
                if (posterBusy) posterTimer = setTimeout(posterLoad, 3000);
            }).catch(posterError);
        }
        function posterPost(action, data) {
            ["Scan", "Execute"].forEach(function (id) { page.querySelector("#PosterRepair" + id).disabled = true; });
            return Promise.resolve().then(function () { return ApiClient.ajax({type:"POST",url:ApiClient.getUrl("EmbyAutoAllow/PosterRepair/" + action),dataType:"json",data:data || {}}); })
                .then(function () { return posterLoad(); }).catch(function (e) { posterError(e); page.querySelector("#PosterRepairScan").disabled = false; page.querySelector("#PosterRepairExecute").disabled = false; });
        }
        page.querySelector("#PosterRepairScan").addEventListener("click", function () { posterOffset = 0; posterPost("Scan"); });
        page.querySelector("#PosterRepairCancel").addEventListener("click", function () { posterPost("Cancel"); });
        page.querySelector("#PosterRepairExecute").addEventListener("click", function () {
            var selected = Array.prototype.slice.call(page.querySelectorAll(".posterRepairItem:checked"));
            if (!selected.length) { posterError({message:"请先逐项查看并勾选要替换的影片。"}); return; }
            posterPost("Execute", {ScanId:posterScanId,ItemIds:selected.map(function (x) { return x.value; }).join(","),ConfirmScreenshotIds:selected.filter(function (x) { return x.getAttribute("data-review") === "true"; }).map(function (x) { return x.value; }).join(",")});
        });
        page.querySelector("#PosterRepairPrevious").addEventListener("click", function () { posterOffset = Math.max(0,posterOffset - 100); posterLoad(); });
        page.querySelector("#PosterRepairNext").addEventListener("click", function () { posterOffset += 100; posterLoad(); });
        page.querySelector("#PosterRepairSave").addEventListener("click", function () {
            if (!librariesLoaded) { posterError({message:"媒体库列表尚未读取成功。"}); return; }
            ApiClient.getPluginConfiguration(pluginId).then(function (config) {
                config.PosterRepairLibraryIds = Array.prototype.map.call(page.querySelectorAll(".posterRepairLibraryCheckbox:checked"), function (x) { return x.value; }).join(",");
                return ApiClient.updatePluginConfiguration(pluginId,config);
            }).then(function () { page.querySelector("#PosterRepairStatus").textContent = "修复范围已保存；点击扫描生成新预览。"; }).catch(posterError);
        });
        page.addEventListener("viewshow", function () { posterVisible = true; posterLoad(); });
        page.addEventListener("viewhide", function () { posterVisible = false; if (posterTimer) clearTimeout(posterTimer); });
        Array.prototype.forEach.call(page.querySelectorAll(".eaNav button"), function (button) {
            button.addEventListener("click", function () {
                var panel = page.querySelector("#" + button.getAttribute("data-panel"));
                if (panel && typeof panel.scrollIntoView === "function") panel.scrollIntoView({behavior: "smooth", block: "start"});
            });
        });
        var latestVersion = null;
        var installationBusy = false;
        var updateChecking = false, updateLoaded = false;
        var autoRestartSaving = false, autoRestartKnown = false, autoRestartEnabled = false, autoRestartPending = false, autoRestartInFlight = false;
        var restartBusy = false, restartRequested = false, restartGeneration = 0;
        var latestUpdateAvailable = false;
        var librariesLoaded = false;
        var completionTimer = null;
        var completionGeneration = 0;
        var completionBusy = false;
        var completionSubmitting = false;
        var completionLoaded = false;
        var healthTimer = null;
        var healthRunning = false;
        var healthActionPending = false;
        var lastHealthStatus = "Idle";
        var healthActionGeneration = 0;
        var healthSlowTimer = null;
        var healthVisible = false;
        var healthStatusRequest = 0;
        var healthIssueStart = 0;
        var healthIssueTotal = 0;
        var healthIssueRequest = 0;
        var healthReportStamp = null;
        var libraryPickers = page.querySelectorAll(".libraryPicker");
        Array.prototype.forEach.call(libraryPickers, function (picker) {
            var list = picker.querySelector(".libraryOptions");
            picker.querySelector(".pickerClear").addEventListener("click", function () {
                Array.prototype.forEach.call(list.querySelectorAll("input"), function (checkbox) {
                    checkbox.checked = false;
                });
                updateLibrarySummary(page, list.id);
                list.dispatchEvent(new Event("change", {bubbles: true}));
                picker.open = false;
                picker.querySelector("summary").focus();
            });
            picker.addEventListener("keydown", function (event) {
                if (event.key === "Escape") { picker.open = false; picker.querySelector("summary").focus(); }
            });
            picker.addEventListener("toggle", function () {
                if (picker.open) {
                    updatePickerTheme(picker);
                    Array.prototype.forEach.call(libraryPickers, function (other) {
                        if (other !== picker) other.open = false;
                    });
                }
            });
        });
        function closePickers() {
            Array.prototype.forEach.call(libraryPickers, function (picker) { picker.open = false; });
        }
        page.addEventListener("click", function (event) {
            if (!Array.prototype.some.call(libraryPickers, function (picker) { return picker.contains(event.target); })) closePickers();
        });
        page.addEventListener("keydown", function (event) {
            if (event.key === "Escape") closePickers();
        });
        page.addEventListener("viewhide", function () {
            healthVisible = false;
            healthStatusRequest++;
            healthIssueRequest++;
            closePickers();
            if (healthTimer) window.clearTimeout(healthTimer);
            healthTimer = null;
        });

        function completionButton() {
            page.querySelector("#CompletionStart").disabled = !completionLoaded || completionBusy || completionSubmitting;
        }
        function showCompletion(status) {
            completionLoaded = true;
            completionBusy = !!status.Running || (status.RunningTasks || []).length > 0;
            page.querySelector("#CompletionStatus").textContent = status.Message || "等待启动神医任务。";
            page.querySelector("#CompletionNotice").textContent = status.Notice || "";
            var details = [];
            if (typeof status.Progress === "number") details.push("神医进度：" + status.Progress.toFixed(1) + "%");
            if ((status.RunningTasks || []).length) details.push("正在运行：" + status.RunningTasks.join("、"));
            page.querySelector("#CompletionProgress").textContent = details.join("；");
            completionButton();
        }
        function loadCompletion() {
            if (!healthVisible) return;
            var generation = ++completionGeneration;
            ApiClient.getJSON(ApiClient.getUrl("EmbyAutoAllow/Completion/Status")).then(function (status) {
                if (generation !== completionGeneration || !healthVisible) return;
                showCompletion(status);
            }).catch(function (error) {
                if (generation !== completionGeneration || !healthVisible) return;
                completionLoaded = false; completionButton();
                page.querySelector("#CompletionStatus").textContent = "读取神医联动状态失败：" + (error.message || error);
            }).then(function () {
                if (generation !== completionGeneration || !healthVisible) return;
                if (completionTimer) clearTimeout(completionTimer);
                completionTimer = setTimeout(loadCompletion, 3000);
            });
        }
        page.querySelector("#CompletionStart").addEventListener("click", function () {
            if (completionSubmitting || !completionLoaded || completionBusy) return;
            completionSubmitting = true; completionButton();
            var generation = ++completionGeneration;
            if (completionTimer) { clearTimeout(completionTimer); completionTimer = null; }
            page.querySelector("#CompletionStatus").textContent = "正在启动神医原生补齐计划任务……";
            Promise.resolve().then(function () {
                return ApiClient.ajax({type: "POST", url: ApiClient.getUrl("EmbyAutoAllow/Completion/Start"), dataType: "json", data: {TaskKind: "media"}});
            })
                .then(function (status) { if (generation === completionGeneration && healthVisible) showCompletion(status); })
                .catch(function (error) {
                    if (generation !== completionGeneration || !healthVisible) return;
                    page.querySelector("#CompletionStatus").textContent = "未能启动补齐：" + healthError(error);
                }).then(function () {
                    completionSubmitting = false;
                    if (generation !== completionGeneration || !healthVisible) return;
                    completionButton(); completionTimer = setTimeout(loadCompletion, 5000);
                });
        });
        page.addEventListener("viewhide", function () {
            completionGeneration++;
            if (completionTimer) { clearTimeout(completionTimer); completionTimer = null; }
        });

        function healthPost(action, data) {
            // Some clients throw before returning a promise (for example while offline).
            return Promise.resolve().then(function () {
                return ApiClient.ajax({
                    type: "POST", url: ApiClient.getUrl("EmbyAutoAllow/Health/" + action),
                    dataType: "json", data: data || {}
                });
            });
        }

        function setHealthFilterOptions(result) {
            var select = page.querySelector("#HealthLibraryFilter");
            var selected = select.value;
            select.innerHTML = "";
            var all = document.createElement("option");
            all.value = "";
            all.textContent = "全部媒体库";
            select.appendChild(all);
            (result.Libraries || []).forEach(function (library) {
                var option = document.createElement("option");
                option.value = library.LibraryId;
                option.textContent = library.LibraryName;
                select.appendChild(option);
            });
            select.value = selected;
        }

        function countButton(value, percent, libraryId, filter) {
            var button = document.createElement("button");
            button.type = "button";
            button.className = "healthCountButton";
            button.textContent = value + "（" + Number(percent || 0).toFixed(2) + "%）";
            button.addEventListener("click", function () {
                page.querySelector("#HealthLibraryFilter").value = libraryId;
                page.querySelector("#HealthTypeFilter").value = filter;
                loadHealthIssues(0);
            });
            return button;
        }

        function showHealthStatus(result) {
            if (!healthVisible) return;
            var statusNames = {
                Idle: "尚未扫描", Running: "正在扫描", Completed: "已完成",
                Interrupted: "上次扫描被重启中断", Failed: "扫描失败", Cancelled: "已停止"
            };
            var running = result.Status === "Running";
            lastHealthStatus = result.Status || "Idle";
            healthRunning = running;
            page.querySelector("#HealthStatus").textContent =
                (statusNames[result.Status] || result.Status || "未知状态") +
                (result.Message ? "：" + result.Message : "");
            page.querySelector("#HealthAutoRecheck").textContent = (result.AutoRecheckMessage || "") +
                (result.AutoRecheckPending ? "（待复查 " + result.AutoRecheckPending + " 个媒体库）" : "");
            page.querySelector("#HealthProgress").value = result.ProgressPercent || 0;
            page.querySelector("#HealthProgressText").textContent =
                "已检查视频 " + (result.ScannedFiles || 0) + " / " + (result.TotalFiles || 0) +
                "（" + Number(result.ProgressPercent || 0).toFixed(2) + "%）" +
                (result.CurrentLibraryName ? "；当前媒体库：" + result.CurrentLibraryName +
                    " " + (result.CurrentLibraryScanned || 0) + " / " + (result.CurrentLibraryTotal || 0) : "");
            page.querySelector("#HealthStart").disabled = running || healthActionPending;
            page.querySelector("#HealthResume").disabled = running || healthActionPending ||
                ["Interrupted", "Failed", "Cancelled"].indexOf(result.Status) === -1;
            page.querySelector("#HealthCancel").disabled = !running || healthActionPending;

            var body = page.querySelector("#HealthLibraries");
            body.innerHTML = "";
            var libraries = (result.Libraries || []).slice().sort(function (left, right) {
                return (right.MissingPrimaryImage + right.MissingVideoMediaInfo) -
                    (left.MissingPrimaryImage + left.MissingVideoMediaInfo);
            });
            libraries.forEach(function (library) {
                var row = document.createElement("tr");
                var name = document.createElement("td");
                name.textContent = library.LibraryName;
                row.appendChild(name);
                var total = document.createElement("td");
                total.textContent = library.TotalFiles;
                row.appendChild(total);
                var image = document.createElement("td");
                image.appendChild(countButton(library.MissingPrimaryImage,
                    library.MissingPrimaryImagePercent, library.LibraryId, "image"));
                row.appendChild(image);
                var media = document.createElement("td");
                media.appendChild(countButton(library.MissingVideoMediaInfo,
                    library.MissingVideoMediaInfoPercent, library.LibraryId, "media"));
                row.appendChild(media);
                var both = document.createElement("td");
                both.appendChild(countButton(library.MissingBoth,
                    library.MissingBothPercent, library.LibraryId, "both"));
                row.appendChild(both);
                var state = document.createElement("td");
                state.textContent = library.Completed ? "完成" : "扫描中/待复核";
                row.appendChild(state);
                body.appendChild(row);
            });
            if (!libraries.length) body.innerHTML = "<tr><td colspan=\"6\">暂无扫描结果。</td></tr>";
            [["StatTotal","TotalFiles"],["StatImage","MissingPrimaryImage"],["StatMedia","MissingVideoMediaInfo"],["StatBoth","MissingBoth"]].forEach(function (mapping) {
                page.querySelector("#" + mapping[0]).textContent = libraries.length ? libraries.reduce(function (sum, library) { return sum + Number(library[mapping[1]] || 0); }, 0).toLocaleString() : "—";
            });
            setHealthFilterOptions(result);
            page.querySelector("#HealthRecheck").disabled = running || healthActionPending || !page.querySelector("#HealthLibraryFilter").value;

            if (healthTimer) window.clearTimeout(healthTimer);
            healthTimer = null;
            var stamp = [result.ScanId || "", result.UpdatedUtc || "", result.Status || ""].join("|");
            if (healthReportStamp !== null && healthReportStamp !== stamp && !running &&
                page.querySelector("#HealthDetails").open) loadHealthIssues(healthIssueStart);
            healthReportStamp = stamp;
            // A native scheduled task may finish while this page was idle; keep watching for its recheck.
            healthTimer = window.setTimeout(loadHealthStatus, running ? 1500 : 5000);
        }

        function loadHealthStatus() {
            if (!healthVisible) return;
            var requestNumber = ++healthStatusRequest;
            ApiClient.getJSON(ApiClient.getUrl("EmbyAutoAllow/Health/Status"))
                .then(function (result) {
                    if (healthVisible && requestNumber === healthStatusRequest && !healthActionPending) showHealthStatus(result);
                })
                .catch(function (error) {
                    if (!healthVisible || requestNumber !== healthStatusRequest || healthActionPending) return;
                    page.querySelector("#HealthStatus").textContent = "读取健康检查状态失败：" + (error.message || error);
                    if (healthTimer) window.clearTimeout(healthTimer);
                    healthTimer = window.setTimeout(loadHealthStatus, 5000);
                });
        }

        function loadHealthIssues(startIndex) {
            page.querySelector("#HealthDetails").open = true;
            var requestedStart = Math.max(0, Number(startIndex) || 0);
            var requestNumber = ++healthIssueRequest;
            page.querySelector("#HealthPrevious").disabled = true;
            page.querySelector("#HealthNext").disabled = true;
            var libraryId = page.querySelector("#HealthLibraryFilter").value;
            var filter = page.querySelector("#HealthTypeFilter").value;
            var url = ApiClient.getUrl("EmbyAutoAllow/Health/Issues") +
                "?LibraryId=" + encodeURIComponent(libraryId) +
                "&Filter=" + encodeURIComponent(filter) + "&StartIndex=" + requestedStart + "&Limit=200";
            page.querySelector("#HealthIssueCount").textContent = "正在读取明细……";
            ApiClient.getJSON(url).then(function (result) {
                if (requestNumber !== healthIssueRequest) return;
                var items = result.Items || [];
                healthIssueStart = result.StartIndex === undefined ? requestedStart : result.StartIndex;
                healthIssueTotal = result.TotalRecordCount || 0;
                if (healthIssueStart > 0 && healthIssueStart >= healthIssueTotal) {
                    loadHealthIssues(healthIssueTotal ? Math.floor((healthIssueTotal - 1) / 200) * 200 : 0);
                    return;
                }
                page.querySelector("#HealthPrevious").disabled = healthIssueStart <= 0;
                page.querySelector("#HealthNext").disabled = healthIssueStart + 200 >= healthIssueTotal;
                page.querySelector("#HealthPageNumber").textContent = "第 " + (Math.floor(healthIssueStart / 200) + 1) +
                    " / " + Math.max(1, Math.ceil(healthIssueTotal / 200)) + " 页";
                page.querySelector("#HealthIssueCount").textContent =
                    "符合条件 " + healthIssueTotal + " 项；当前显示 " + (items.length ? healthIssueStart + 1 : 0) + "–" +
                    (healthIssueStart + items.length) + " 项。" + (result.Notice ? " " + result.Notice : "");
                var body = page.querySelector("#HealthIssues");
                body.innerHTML = "";
                items.forEach(function (item) {
                    var row = document.createElement("tr");
                    var libraryCell = document.createElement("td");
                    libraryCell.textContent = item.LibraryName || "未知媒体库";
                    row.appendChild(libraryCell);
                    var identity = document.createElement("td");
                    identity.className = "healthIdentity";
                    var title = document.createElement("strong");
                    title.textContent = (item.SeriesName || item.Name || "未命名媒体") +
                        (item.TmdbId ? " · TMDB " + item.TmdbId : "");
                    identity.appendChild(title);
                    if (item.ItemType === "Episode" || item.SeriesName) {
                        var episode = document.createElement("div");
                        var numbering = [];
                        if (typeof item.SeasonNumber === "number") numbering.push(item.SeasonNumber === 0 ? "特别篇" : "第 " + item.SeasonNumber + " 季");
                        if (typeof item.EpisodeNumber === "number") numbering.push("第 " + item.EpisodeNumber +
                            (typeof item.EpisodeEndNumber === "number" && item.EpisodeEndNumber > item.EpisodeNumber ? "–" + item.EpisodeEndNumber : "") + " 集");
                        episode.textContent = numbering.join(" · ") + (item.Name ? (numbering.length ? " · " : "") + item.Name : "");
                        identity.appendChild(episode);
                    }
                    row.appendChild(identity);
                    var path = document.createElement("td");
                    path.className = "healthPath";
                    path.textContent = item.Path || "";
                    row.appendChild(path);
                    var image = document.createElement("td");
                    image.textContent = item.MissingPrimaryImage ? "缺失" : "正常";
                    row.appendChild(image);
                    var media = document.createElement("td");
                    media.textContent = item.MissingVideoMediaInfo ? "缺失" :
                        ((item.VideoCodec || "未知编码") + " " + (item.Width || "?") + "×" + (item.Height || "?"));
                    row.appendChild(media);
                    body.appendChild(row);
                });
                if (!items.length) body.innerHTML = "<tr><td colspan=\"5\">没有符合条件的缺失项目。</td></tr>";
            }).catch(function (error) {
                if (requestNumber !== healthIssueRequest) return;
                page.querySelector("#HealthIssueCount").textContent = "读取明细失败：" + (error.message || error);
            });
        }

        function healthError(error) {
            var response = error && (error.responseJSON || error);
            var status = response && response.ResponseStatus;
            if (status && status.Message) return status.Message;
            if (error && error.responseText) {
                try {
                    response = JSON.parse(error.responseText);
                    if (response.ResponseStatus && response.ResponseStatus.Message) return response.ResponseStatus.Message;
                } catch (_) { }
            }
            return error && (error.message || error.statusText || (error.status ? "HTTP " + error.status : "")) || "服务器未返回错误详情，请检查连接和 Emby 日志。";
        }
        function healthAction(action, data, message, failure, recheck) {
            if (healthActionPending || (action === "Start" && healthRunning)) return;
            healthActionPending = true;
            var generation = ++healthActionGeneration;
            // An earlier GET must not overwrite the immediate click feedback.
            healthStatusRequest++;
            if (healthTimer) { clearTimeout(healthTimer); healthTimer = null; }
            ["#HealthStart", "#HealthResume", "#HealthRecheck", "#HealthCancel"].forEach(function (id) { page.querySelector(id).disabled = true; });
            page.querySelector("#HealthStatus").textContent = message;
            healthSlowTimer = setTimeout(function () {
                if (generation === healthActionGeneration && healthVisible && healthActionPending)
                    page.querySelector("#HealthStatus").textContent = "请求已提交，服务器尚未确认。正在等待，请勿重复启动；可在 Emby 计划任务或日志查看状态。";
            }, 15000);
            return healthPost(action, data).then(function (result) {
                if (generation !== healthActionGeneration) return;
                healthActionPending = false;
                if (!healthVisible) return;
                showHealthStatus(result);
                if (recheck) loadHealthIssues(0);
            }).catch(function (error) {
                if (generation !== healthActionGeneration) return;
                healthActionPending = false;
                if (!healthVisible) return;
                page.querySelector("#HealthStatus").textContent = failure + healthError(error);
                page.querySelector("#HealthStart").disabled = healthRunning;
                page.querySelector("#HealthResume").disabled = healthRunning || ["Interrupted", "Failed", "Cancelled"].indexOf(lastHealthStatus) === -1;
                page.querySelector("#HealthCancel").disabled = !healthRunning;
                page.querySelector("#HealthRecheck").disabled = healthRunning || !page.querySelector("#HealthLibraryFilter").value;
                if (healthRunning) healthTimer = setTimeout(loadHealthStatus, 3000);
            }).then(function () {
                if (generation === healthActionGeneration && healthSlowTimer) { clearTimeout(healthSlowTimer); healthSlowTimer = null; }
            });
        }
        page.addEventListener("viewhide", function () {
            if (healthSlowTimer) { clearTimeout(healthSlowTimer); healthSlowTimer = null; }
        });
        page.querySelector("#HealthStart").addEventListener("click", function () {
            healthAction("Start", {Resume: false}, "正在启动完整扫描，建立检查名单……", "启动失败：");
        });
        page.querySelector("#HealthResume").addEventListener("click", function () {
            healthAction("Start", {Resume: true}, "正在恢复已保存的检查进度……", "继续失败：");
        });
        page.querySelector("#HealthCancel").addEventListener("click", function () {
            healthAction("Cancel", {}, "正在请求停止，等待当前批次保存……", "停止失败：");
        });
        page.querySelector("#HealthLoadIssues").addEventListener("click", function () { loadHealthIssues(0); });
        page.querySelector("#HealthPrevious").addEventListener("click", function () { loadHealthIssues(healthIssueStart - 200); });
        page.querySelector("#HealthNext").addEventListener("click", function () { loadHealthIssues(healthIssueStart + 200); });
        page.querySelector("#HealthLibraryFilter").addEventListener("change", function () {
            page.querySelector("#HealthRecheck").disabled = healthRunning || healthActionPending || !this.value;
            loadHealthIssues(0);
        });
        page.querySelector("#HealthTypeFilter").addEventListener("change", function () { loadHealthIssues(0); });
        page.querySelector("#HealthRecheck").addEventListener("click", function () {
            var libraryId = page.querySelector("#HealthLibraryFilter").value;
            if (!libraryId || healthRunning || healthActionPending) return;
            healthAction("Start", {Resume: false, LibraryId: libraryId}, "正在启动所选媒体库复查……", "复查失败：", true);
        });

        function syncUpdateButtons() {
            var busy = installationBusy || updateChecking || restartBusy || restartRequested || autoRestartInFlight;
            page.querySelector("#CheckUpdate").disabled = busy;
            page.querySelector("#InstallUpdate").disabled = busy || !latestUpdateAvailable;
            page.querySelector("#RestartEmby").disabled = busy || !updateLoaded;
            page.querySelector("#ConfirmRestart").disabled = busy;
            page.querySelector("#CancelRestart").disabled = restartBusy || restartRequested;
            page.querySelector("#AutoRestartAfterUpdate").disabled = autoRestartSaving || !autoRestartKnown || autoRestartInFlight;
            page.querySelector("#CancelAutoRestart").disabled = autoRestartSaving || !autoRestartKnown || !autoRestartPending || autoRestartInFlight;
        }

        function renderAutoRestart(status) {
            if (!status) return;
            autoRestartKnown = true; autoRestartEnabled = status.Enabled === true;
            autoRestartPending = status.Pending === true; autoRestartInFlight = status.State === "Requested";
            if (!autoRestartSaving) page.querySelector("#AutoRestartAfterUpdate").checked = autoRestartEnabled;
            var message = status.Message || (autoRestartEnabled ? "已开启，安装更新后等待空闲自动重启。" : "未开启自动重启。");
            if (status.TargetVersion) message = "版本 " + status.TargetVersion + "：" + message;
            if (status.RestartAtUtc) {
                var at = new Date(status.RestartAtUtc);
                if (!isNaN(at.getTime())) message += " 预计重启时间：" + at.toLocaleString() + "（出现新任务会重新等待）。";
            }
            page.querySelector("#AutoRestartStatus").textContent = message;
            page.querySelector("#RuntimeAutoRestart").textContent = autoRestartPending || autoRestartInFlight || status.State === "Failed" || status.State === "Uncertain" ? "更新后自动重启：" + message : "";
            syncUpdateButtons();
        }

        function hideRestartPrompt() { page.querySelector("#RestartPrompt").hidden = true; }

        function showUpdate(result) {
            page.querySelector("#UpdateMessage").textContent = result.Message || "";
            if (result.Success === false) {
                return;
            }
            updateLoaded = true;
            renderAutoRestart(result.AutoRestart);
            latestVersion = result.LatestVersion || null;
            latestUpdateAvailable = result.UpdateAvailable === true;
            page.querySelector("#UpdateVersions").textContent =
                "当前运行版本：" + (result.CurrentVersion || "未知") +
                (result.LatestVersion ? "　最新版本：" + result.LatestVersion : "") +
                (result.RestartRequired ? "　已安装：" + result.InstalledVersion + "（待重启）" : "");
            page.querySelector("#UpdateNotes").textContent = result.Notes || "";
            syncUpdateButtons();
        }

        function updateError(error) {
            page.querySelector("#UpdateMessage").textContent =
                "更新操作失败：" + healthError(error);
        }

        function postUpdate(action, data) {
            return ApiClient.ajax({
                type: "POST",
                url: ApiClient.getUrl("EmbyAutoAllow/Update/" + action),
                dataType: "json",
                data: data || {}
            });
        }

        function changeAutoRestart(action, data) {
            if (autoRestartSaving) return;
            autoRestartSaving = true; syncUpdateButtons();
            postUpdate(action, data).then(function (result) {
                if (result.Success === false) throw new Error(result.Message || "自动重启设置失败。");
                showUpdate(result);
            }).catch(function (error) {
                page.querySelector("#AutoRestartStatus").textContent = "操作失败：" + healthError(error);
            }).then(function () {
                autoRestartSaving = false;
                page.querySelector("#AutoRestartAfterUpdate").checked = autoRestartEnabled;
                syncUpdateButtons();
            });
        }
        page.querySelector("#AutoRestartAfterUpdate").addEventListener("change", function () {
            changeAutoRestart("AutoRestart", { Enabled: this.checked });
        });
        page.querySelector("#CancelAutoRestart").addEventListener("click", function () {
            changeAutoRestart("CancelAutoRestart", {});
        });

        page.querySelector("#CheckUpdate").addEventListener("click", function () {
            if (installationBusy || updateChecking || restartBusy || restartRequested) return;
            hideRestartPrompt();
            updateChecking = true;
            syncUpdateButtons();
            page.querySelector("#UpdateMessage").textContent = "正在检查更新……";
            Promise.resolve().then(function () { return postUpdate("Check"); }).then(showUpdate).catch(updateError).then(function () {
                updateChecking = false;
                syncUpdateButtons();
            });
        });

        page.querySelector("#InstallUpdate").addEventListener("click", function () {
            if (installationBusy || updateChecking || restartBusy || restartRequested || autoRestartInFlight) {
                return;
            }
            if (!latestUpdateAvailable || !latestVersion) {
                page.querySelector("#UpdateMessage").textContent = "请先检查更新，确认有可安装的新版本。";
                return;
            }
            hideRestartPrompt();
            installationBusy = true;
            syncUpdateButtons();
            page.querySelector("#UpdateMessage").textContent = "正在下载、校验并安装 " + latestVersion + "，请稍候……";
            Promise.resolve().then(function () { return postUpdate("Install", { ExpectedVersion: latestVersion }); }).then(showUpdate).catch(updateError).then(function () {
                installationBusy = false;
                syncUpdateButtons();
            });
        });

        function restartPreflight(cancelAutomatic) {
            return Promise.all([
                ApiClient.getJSON(ApiClient.getUrl("System/Info")),
                ApiClient.getJSON(ApiClient.getUrl("EmbyAutoAllow/Update/Status")),
                ApiClient.getJSON(ApiClient.getUrl("EmbyAutoAllow/Processing/Status"))
            ]).then(function (results) {
                if (results[0].CanSelfRestart !== true)
                    throw new Error("当前 Emby 部署不支持自行重启，请在宿主机或容器管理中手动重启。");
                var status = results[1];
                if (status.Success === false || status.TaskStatusKnown !== true || !Array.isArray(status.RunningTasks))
                    throw new Error("暂时无法确认运行任务，请稍后重试。");
                if (status.RunningTasks.length)
                    throw new Error("目前有正在运行的任务：" + status.RunningTasks.join("、") + "。请等任务结束后再点击重启。");
                var runtime = results[2] && results[2].Runtime;
                if (!runtime || runtime.StatusKnown !== true || !Array.isArray(runtime.Tasks) || !Array.isArray(runtime.Activities))
                    throw new Error("顶部任务详情尚未确认，请等状态读取完整后再重启。");
                if (runtime.Tasks.length || runtime.Activities.length)
                    throw new Error("目前仍有任务或后台处理：" + runtime.Tasks.map(function (task) { return task.Name || "未命名任务"; }).concat(runtime.Activities).join("、") + "。请等结束后再重启。");
                if (status.AutoRestart && status.AutoRestart.State === "Requested")
                    throw new Error("自动重启请求已经提交，请等待 Emby 恢复，勿重复重启。");
                if (cancelAutomatic && status.AutoRestart && status.AutoRestart.Pending) {
                    return postUpdate("CancelAutoRestart", {}).then(function (result) {
                        if (result.Success === false || !result.AutoRestart || result.AutoRestart.Pending || result.AutoRestart.State === "Requested")
                            throw new Error("未能取消自动重启等待，请查看顶部状态，勿重复提交重启。");
                        renderAutoRestart(result.AutoRestart);
                        return restartPreflight(false);
                    });
                }
                return status;
            });
        }

        function prepareRestart(confirming) {
            if (installationBusy || updateChecking || restartBusy || restartRequested || !updateLoaded) return;
            if (confirming && page.querySelector("#RestartPrompt").hidden) return;
            var generation = ++restartGeneration;
            restartBusy = true;
            syncUpdateButtons();
            page.querySelector("#RestartStatus").textContent = "正在检查 Emby 重启能力和运行任务……";
            restartPreflight(confirming).then(function (status) {
                if (generation !== restartGeneration) return;
                if (!confirming) {
                    page.querySelector("#RestartConfirmText").textContent = "目前没有正在运行的任务。" +
                        (status.RestartRequired ? "已安装版本 " + status.InstalledVersion + "，重启后生效。" : "") +
                        "重启将短暂断开播放和管理连接，确定重启 Emby？";
                    page.querySelector("#RestartPrompt").hidden = false;
                    page.querySelector("#RestartStatus").textContent = "请确认是否现在重启。";
                    restartBusy = false;
                    syncUpdateButtons();
                    page.querySelector("#ConfirmRestart").focus();
                    return;
                }
                hideRestartPrompt();
                restartRequested = true;
                page.querySelector("#RestartStatus").textContent = "正在发送重启请求，请勿重复操作……";
                // Native Emby API enforces administrator access. Its successful response has no JSON body.
                return Promise.resolve().then(function () {
                    return ApiClient.ajax({type: "POST", url: ApiClient.getUrl("System/Restart")});
                }).then(function () {
                    page.querySelector("#RestartStatus").textContent = "重启请求已发送。Emby 恢复后请刷新页面，确认运行版本。";
                }, function (error) {
                    if (error && error.status >= 400) {
                        restartRequested = false;
                        page.querySelector("#RestartStatus").textContent = "重启请求失败：" + healthError(error);
                    } else {
                        page.querySelector("#RestartStatus").textContent = "连接已中断，重启结果尚未确认。请稍后刷新页面检查，勿连续发送重启请求。";
                    }
                });
            }).catch(function (error) {
                if (generation !== restartGeneration) return;
                hideRestartPrompt();
                page.querySelector("#RestartStatus").textContent = "未执行重启：" + healthError(error);
            }).then(function () {
                if (generation !== restartGeneration) return;
                restartBusy = false;
                syncUpdateButtons();
            });
        }

        page.querySelector("#RestartEmby").addEventListener("click", function () { prepareRestart(false); });
        page.querySelector("#ConfirmRestart").addEventListener("click", function () { prepareRestart(true); });
        page.querySelector("#CancelRestart").addEventListener("click", function () {
            if (restartBusy || restartRequested) return;
            hideRestartPrompt();
            page.querySelector("#RestartStatus").textContent = "已取消重启。";
            page.querySelector("#RestartEmby").focus();
        });
        page.addEventListener("viewhide", function () {
            restartGeneration++;
            restartBusy = false;
            hideRestartPrompt();
            syncUpdateButtons();
        });

        var processingVisible = false, processingTimer = null, processingGeneration = 0;
        function renderRuntime(result, failure) {
            if (result) renderAutoRestart(result.AutoRestart);
            if (failure && autoRestartPending) page.querySelector("#RuntimeAutoRestart").textContent = "自动重启状态读取失败；后台等待可能仍在继续，请重新连接后查看或取消。";
            var summary = page.querySelector("#RuntimeSummary"), runtime = result && result.Runtime;
            if (failure || !runtime) {
                summary.dataset.state = "unknown";
                summary.textContent = "当前任务状态未知，请勿据此判断可以重启。" + (failure ? "读取失败：" + failure : "等待服务器返回任务详情。");
                return;
            }
            var tasks = runtime.Tasks || [], activities = runtime.Activities || [], body = page.querySelector("#RuntimeTasks");
            activities = activities.map(function (activity) {
                return String(activity).indexOf("神医原生媒体信息追更：") === 0 ? "神医原生媒体信息追更" : activity;
            });
            var busy = tasks.length > 0 || activities.length > 0;
            summary.dataset.state = runtime.StatusKnown !== true ? "unknown" : busy ? "busy" : "idle";
            summary.textContent = runtime.StatusKnown !== true
                ? "任务状态读取不完整，请等待确认后再重启。" + (runtime.Errors || []).join("；")
                : busy ? "有正在运行或收尾的任务，请等待结束后再重启。"
                : "当前未发现正在运行的计划任务或后台处理。点击重启时仍会再次检查。";
            var captured = runtime.CapturedUtc ? new Date(runtime.CapturedUtc) : null;
            page.querySelector("#RuntimeUpdated").textContent = "状态更新时间：" + (captured && !isNaN(captured.getTime()) ? captured.toLocaleString() : "未知");
            body.innerHTML = "";
            tasks.forEach(function (task) {
                var card = document.createElement("article"), title = document.createElement("h3"), info = document.createElement("p");
                card.className = "runtimeTask"; title.textContent = task.Name || "未命名计划任务"; card.appendChild(title);
                var progress = typeof task.Progress === "number" && isFinite(task.Progress) ? Math.max(0, Math.min(100, task.Progress)) : null;
                info.textContent = (task.Category || "未分类") + " · " + (task.State === "Cancelling" ? "正在取消，等待收尾" : "运行中") +
                    " · 进度：" + (progress === null ? "未提供" : progress.toFixed(1) + "%"); card.appendChild(info);
                var bar = document.createElement("progress"); bar.max = 100; if (progress !== null) bar.value = progress;
                bar.setAttribute("aria-label", (task.Name || "任务") + "进度"); card.appendChild(bar);
                var start = task.StartedUtc ? new Date(task.StartedUtc) : null, time = document.createElement("p");
                var seconds = Math.max(0, Math.floor(Number(task.ElapsedSeconds) || 0));
                time.textContent = (task.StartTimeObserved ? "首次发现：" : "开始时间：") +
                    (start && !isNaN(start.getTime()) ? start.toLocaleString() : "未知") + "；" +
                    (task.StartTimeObserved ? "已观察 " : "已运行 ") + Math.floor(seconds / 3600) + " 小时 " + Math.floor(seconds % 3600 / 60) + " 分 " + seconds % 60 + " 秒";
                card.appendChild(time);
                var scope = document.createElement("p");
                scope.textContent = (task.LibraryScopeCapturedAtStart ? "任务启动时范围：" : "首次发现时配置范围（仅供参考）：") +
                    ((task.LibraryNames || []).length ? task.LibraryNames.join("、") : "未提供或暂未确认") +
                    (task.LibraryScopeDescription ? "；" + task.LibraryScopeDescription : "");
                card.appendChild(scope);
                if (task.Description) { var description = document.createElement("p"); description.textContent = task.Description; card.appendChild(description); }
                body.appendChild(card);
            });
            page.querySelector("#RuntimeActivities").textContent = activities.length ? "其他运行状态：\n" + activities.join("\n") : "";
        }
        function loadProcessingStatus() {
            if (processingTimer) { clearTimeout(processingTimer); processingTimer = null; }
            var generation = ++processingGeneration;
            return ApiClient.getJSON(ApiClient.getUrl("EmbyAutoAllow/Processing/Status")).then(function (result) {
                if (!processingVisible || generation !== processingGeneration) return;
                renderRuntime(result);
            }).catch(function (error) {
                if (processingVisible && generation === processingGeneration)
                    renderRuntime(null, error.message || String(error));
            }).then(function () {
                if (processingVisible && generation === processingGeneration)
                    processingTimer = setTimeout(loadProcessingStatus, 3000);
            });
        }
        page.addEventListener("viewhide", function () {
            processingVisible = false; processingGeneration++;
            if (processingTimer) { clearTimeout(processingTimer); processingTimer = null; }
        });

        page.addEventListener("viewshow", function () {
            healthVisible = true;
            completionLoaded = false;
            loadCompletion();
            processingVisible = true;
            loadProcessingStatus();
            librariesLoaded = false;
            closePickers();
            loadHealthStatus();
            ApiClient.getJSON(ApiClient.getUrl("EmbyAutoAllow/Update/Status"))
                .then(showUpdate).catch(updateError);
            Dashboard.showLoadingMsg();
            Promise.all([
                ApiClient.getPluginConfiguration(pluginId),
                getVirtualFolders()
            ]).then(function (responses) {
                var config = responses[0];
                page.querySelector("#Enabled").checked = config.Enabled !== false;
                page.querySelector("#ShowInAdvancedMenu").checked = config.ShowInAdvancedMenu !== false;
                page.querySelector("#AutoCheckUpdates").checked = config.AutoCheckUpdates === true;
                page.querySelector("#EmbyApiKey").value = config.EmbyApiKey || "";
                page.querySelector("#DebounceSeconds").value = config.DebounceSeconds || 30;
                page.querySelector("#ScanIdleSeconds").value = config.ScanIdleSeconds || 15;
                page.querySelector("#MaxBatchSize").value = config.MaxBatchSize || 500;
                page.querySelector("#RefreshImages").checked = config.RefreshImages !== false;
                renderLibraries(page, responses[1], config.TargetLibraryIds, config.TargetLibraryNames,
                    "TargetLibraries", "targetLibraryCheckbox");
                renderLibraries(page, responses[1], config.PosterRepairLibraryIds, "", "PosterRepairLibraries", "posterRepairLibraryCheckbox");
                librariesLoaded = true;
                completionButton();
                page.querySelector("#LibraryLoadStatus").textContent = "勾选库临时放行，刷新元数据并用截图作为封面，不主动提取媒体信息；恢复阻止并清空神医范围（全部未勾选）后，所有库的媒体信息统一追更。每阶段一次，失败不放行兜底。修改后请保存。";
                Dashboard.hideLoadingMsg();
            }).catch(function (error) {
                page.querySelector("#LibraryLoadStatus").textContent =
                    "读取媒体库失败：" + (error.message || error);
                Dashboard.hideLoadingMsg();
            });
        });

        page.querySelector(".EmbyAutoAllowForm").addEventListener("submit", function (event) {
            event.preventDefault();
            if (!librariesLoaded) {
                page.querySelector("#LibraryLoadStatus").textContent = "媒体库列表尚未成功读取，请重新打开设置页后再保存。";
                return false;
            }
            page.querySelector("#SaveStatus").textContent = "正在保存设置……";
            var menuVisibilityChanged = false;
            Dashboard.showLoadingMsg();
            updateLibrarySummary(page, "TargetLibraries");

            ApiClient.getPluginConfiguration(pluginId).then(function (config) {
                config.Enabled = page.querySelector("#Enabled").checked;
                menuVisibilityChanged = (config.ShowInAdvancedMenu !== false) !== page.querySelector("#ShowInAdvancedMenu").checked;
                config.ShowInAdvancedMenu = page.querySelector("#ShowInAdvancedMenu").checked;
                config.AutoCheckUpdates = page.querySelector("#AutoCheckUpdates").checked;
                var checkedLibraries = Array.prototype.slice.call(
                    page.querySelectorAll(".targetLibraryCheckbox:checked"));
                config.TargetLibraryIds = checkedLibraries.map(function (checkbox) {
                    return checkbox.value;
                }).join(",");
                config.TargetLibraryNames = checkedLibraries.map(function (checkbox) {
                    return checkbox.getAttribute("data-name");
                }).join(",");
                // Discard retired completion-only fields returned by older servers/configurations.
                delete config.MissingCoverLibraryIds;
                delete config.MissingCoverLibraryNames;
                config.EmbyApiKey = page.querySelector("#EmbyApiKey").value.trim();
                config.DebounceSeconds = numberValue(page, "#DebounceSeconds", 30);
                config.ScanIdleSeconds = numberValue(page, "#ScanIdleSeconds", 15);
                delete config.CatchupWaitMinutes;
                config.MaxBatchSize = numberValue(page, "#MaxBatchSize", 500);
                config.RefreshImages = page.querySelector("#RefreshImages").checked;

                return ApiClient.updatePluginConfiguration(pluginId, config);
            }).then(function (result) {
                Dashboard.processServerConfigurationUpdateResult(result);
                page.querySelector("#SaveStatus").textContent = "设置已保存。" +
                    (menuVisibilityChanged ? "菜单显示开关已修改，请重启 Emby 并刷新控制台生效。" : "");
                if (processingVisible) loadProcessingStatus();
            }).catch(function (error) {
                Dashboard.hideLoadingMsg();
                page.querySelector("#SaveStatus").textContent = "保存失败：" + (error.message || error);
            });

            return false;
        });
    };
});
