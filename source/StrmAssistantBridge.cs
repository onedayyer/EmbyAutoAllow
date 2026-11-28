using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MediaBrowser.Common;
using MediaBrowser.Model.Logging;

namespace EmbyAutoAllow
{
    internal sealed class StrmAssistantBridge
    {
        private const string MediaInfoOptionsTypeName =
            "StrmAssistant.Options.MediaInfo.MediaInfoExtractOptions";
        private const string StoreTypeName =
            "StrmAssistant.Options.UIBaseClasses.Store.SimpleFileStore`1";

        private static readonly string[] AllowConflicts =
        {
            "CatchAllBlock",
            "CatchAllAllowChapterImage",
            "ExtractOnFileChange"
        };

        private readonly IApplicationHost _applicationHost;
        private readonly ILogger _logger;
        private readonly object _sync = new object();
        private object _cachedStore;
        private INativeCatchupAccess _nativeCatchup;
        internal INativeCatchupAccess NativeCatchup
        {
            get
            {
                lock (_sync)
                {
                    if (_nativeCatchup != null) return _nativeCatchup;
                    var plugin = _applicationHost?.Plugins?.FirstOrDefault(IsStrmAssistantPro);
                    if (plugin == null) throw new InvalidOperationException("未找到已加载的神医 Pro，无法主动投递追更。");
                    return _nativeCatchup = new NativeCatchupAccess(plugin.GetType().Assembly, plugin.AssemblyFilePath);
                }
            }
        }

        internal NativeCatchupState ReadNativeCatchup()
        {
            try { return NativeCatchup.Read(); }
            catch (Exception ex) { return new NativeCatchupState { Error = ex.GetBaseException().Message }; }
        }

        public StrmAssistantBridge(IApplicationHost applicationHost, ILogger logger)
        {
            _applicationHost = applicationHost;
            _logger = logger;
        }

        public bool TrySetAllowed(out string detail)
        {
            return TrySetMode(true, out detail);
        }

        public bool TrySetBlocked(out string detail)
        {
            return TrySetMode(false, out detail);
        }

        private bool TrySetMode(bool allow, out string detail)
        {
            lock (_sync)
            {
                try
                {
                    var store = GetStore();
                    if (store == null)
                    {
                        detail = "StrmAssistant Pro settings store was not found. Confirm that StrmAssistantPro.dll 3.x is installed and loaded.";
                        return false;
                    }

                    var getOptions = FindMethod(store.GetType(), "GetOptions", 0);
                    var setOptions = FindMethod(store.GetType(), "SetOptions", 1);
                    if (getOptions == null || setOptions == null)
                    {
                        _cachedStore = null;
                        detail = "The StrmAssistant settings store does not expose GetOptions/SetOptions.";
                        return false;
                    }

                    var currentOptions = getOptions.Invoke(store, null);
                    if (currentOptions == null)
                    {
                        detail = "StrmAssistant returned empty media-info options.";
                        return false;
                    }

                    // GetOptions returns StrmAssistant's live cached instance. Its FileSaving
                    // handler compares that instance with the value passed to SetOptions to decide
                    // which runtime controls must be rebuilt. Mutating the cached object in place
                    // makes both sides identical, so only the file changes. Submit a clone so the
                    // normal runtime-change pipeline sees ExclusiveControlFeatures as modified.
                    var options = CloneOptions(currentOptions);

                    var exclusiveExtract = options.GetType().GetProperty("ExclusiveExtract");
                    if (exclusiveExtract != null && exclusiveExtract.PropertyType == typeof(bool) &&
                        !(bool)exclusiveExtract.GetValue(options))
                    {
                        detail = "StrmAssistant exclusive extract mode is disabled. Enable it once in StrmAssistant Pro first.";
                        return false;
                    }

                    var featuresProperty = options.GetType().GetProperty("ExclusiveControlFeatures");
                    if (featuresProperty == null || featuresProperty.PropertyType != typeof(string) ||
                        !featuresProperty.CanRead || !featuresProperty.CanWrite)
                    {
                        detail = "ExclusiveControlFeatures was not found. The installed StrmAssistant Pro version is not compatible.";
                        return false;
                    }

                    var before = (string)featuresProperty.GetValue(options) ?? string.Empty;
                    var libraryScopeProperty = options.GetType().GetProperty("LibraryScope");
                    var preservedLibraryScope = libraryScopeProperty != null &&
                                                libraryScopeProperty.PropertyType == typeof(string) &&
                                                libraryScopeProperty.CanRead
                        ? (string)libraryScopeProperty.GetValue(options) ?? string.Empty
                        : null;

                    // StrmAssistant Pro normalizes LibraryScope in its FileSaving handler by
                    // retaining only ids present in the transient LibraryList UI property.
                    // GetOptions() normally has an empty LibraryList outside the settings page,
                    // so saving an unrelated ExclusiveControlFeatures change would otherwise
                    // erase the user's library selection and turn an empty scope into ALL.
                    if (!PrepareLibraryScopeForSave(options, preservedLibraryScope, out var scopeDetail))
                    {
                        detail = scopeDetail;
                        return false;
                    }

                    var features = ParseFeatures(before);
                    if (allow)
                    {
                        foreach (var conflict in AllowConflicts)
                        {
                            features.Remove(conflict);
                        }

                        features.Remove("CatchAllAllow");
                        features.Add("CatchAllAllow");
                    }
                    else
                    {
                        features.Remove("CatchAllAllow");
                        features.Remove("CatchAllAllowChapterImage");
                        features.Remove("ExtractOnFileChange");
                        features.Remove("CatchAllBlock");
                        features.Add("CatchAllBlock");
                    }

                    var after = string.Join(",", features);
                    featuresProperty.SetValue(options, after);
                    setOptions.Invoke(store, new[] { options });

                    var appliedOptions = getOptions.Invoke(store, null);
                    var applied = ParseFeatures(appliedOptions == null ? null : (string)featuresProperty.GetValue(appliedOptions));
                    var expected = allow ? "CatchAllAllow" : "CatchAllBlock";
                    var opposite = allow ? "CatchAllBlock" : "CatchAllAllow";
                    if (!applied.Contains(expected) || applied.Contains(opposite) ||
                        applied.Contains("CatchAllAllowChapterImage") || applied.Contains("ExtractOnFileChange"))
                    {
                        detail = "StrmAssistant did not retain the requested exclusive mode after saving. Expected " + expected + ".";
                        _logger.Error(detail);
                        return false;
                    }

                    if (preservedLibraryScope != null)
                    {
                        var savedOptions = getOptions.Invoke(store, null);
                        var savedScope = savedOptions == null
                            ? null
                            : (string)libraryScopeProperty.GetValue(savedOptions) ?? string.Empty;
                        if (!string.Equals(preservedLibraryScope, savedScope, StringComparison.Ordinal))
                        {
                            if (savedOptions == null)
                            {
                                detail = "Safety check failed: StrmAssistant returned no options after saving. " +
                                         "Mode switching has been stopped.";
                                _logger.Error(detail);
                                return false;
                            }

                            var repairOptions = CloneOptions(savedOptions);
                            libraryScopeProperty.SetValue(repairOptions, preservedLibraryScope);
                            if (!PrepareLibraryScopeForSave(repairOptions, preservedLibraryScope, out scopeDetail))
                            {
                                detail = "Safety check detected a changed LibraryScope and repair failed: " + scopeDetail;
                                _logger.Error(detail);
                                return false;
                            }

                            setOptions.Invoke(store, new[] { repairOptions });
                            var verifiedOptions = getOptions.Invoke(store, null);
                            var verifiedScope = verifiedOptions == null
                                ? null
                                : (string)libraryScopeProperty.GetValue(verifiedOptions) ?? string.Empty;
                            if (!string.Equals(preservedLibraryScope, verifiedScope, StringComparison.Ordinal))
                            {
                                detail = "CRITICAL: StrmAssistant LibraryScope could not be restored after mode switching. " +
                                         "Expected '" + preservedLibraryScope + "', got '" + verifiedScope + "'.";
                                _logger.Error(detail);
                                return false;
                            }

                            _logger.Warn(
                                "StrmAssistant changed LibraryScope while saving; the original value was restored automatically: {0}",
                                preservedLibraryScope);
                        }
                    }

                    detail = string.Equals(before, after, StringComparison.Ordinal)
                        ? "Setting was already correct. LibraryScope was preserved."
                        : "ExclusiveControlFeatures: " + before + " -> " + after +
                          "; LibraryScope was preserved.";
                    return true;
                }
                catch (TargetInvocationException ex)
                {
                    _cachedStore = null;
                    var actual = ex.InnerException ?? ex;
                    detail = actual.GetType().Name + ": " + actual.Message;
                    _logger.ErrorException("StrmAssistant settings update failed.", actual);
                    return false;
                }
                catch (Exception ex)
                {
                    _cachedStore = null;
                    detail = ex.GetType().Name + ": " + ex.Message;
                    _logger.ErrorException("StrmAssistant bridge failed.", ex);
                    return false;
                }
            }
        }

        // Change the native task scope through the same live store used by the Pro UI.
        internal string ReadLibraryScope(bool forExtraction = false)
        {
            lock (_sync)
            {
                var store = GetStore() ?? throw new InvalidOperationException("未找到神医 Pro 3.x 的设置。");
                var options = FindMethod(store.GetType(), "GetOptions", 0)?.Invoke(store, null);
                if (forExtraction && string.Equals(options?.GetType().GetProperty("PersistMediaInfoMode")?.GetValue(options)?.ToString(), "Restore", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("神医当前为仅还原模式，请先在神医中关闭仅还原，再运行补齐。");
                return (string)options?.GetType().GetProperty("LibraryScope")?.GetValue(options)
                    ?? throw new InvalidOperationException("神医版本未提供媒体库范围。");
            }
        }

        internal bool ReadImageCaptureEnabled()
        {
            lock (_sync)
            {
                var store = GetStore() ?? throw new InvalidOperationException("未找到神医 Pro 3.x 的设置。");
                var options = FindMethod(store.GetType(), "GetOptions", 0)?.Invoke(store, null);
                return options?.GetType().GetProperty("EnableImageCapture")?.GetValue(options) is bool enabled && enabled;
            }
        }

        internal void SetTaskLibraryScope(string[] libraryIds)
        {
            if (libraryIds == null || libraryIds.Length == 0 || libraryIds.Any(string.IsNullOrWhiteSpace))
                throw new InvalidOperationException("请至少选择一个媒体库；不会使用空范围运行全库。");
            lock (_sync)
            {
                var store = GetStore() ?? throw new InvalidOperationException("未找到神医 Pro 3.x 的设置。");
                var get = FindMethod(store.GetType(), "GetOptions", 0);
                var set = FindMethod(store.GetType(), "SetOptions", 1);
                if (get == null || set == null) throw new InvalidOperationException("神医设置接口不兼容。");
                var current = get.Invoke(store, null) ?? throw new InvalidOperationException("神医设置尚未就绪。");
                var options = CloneOptions(current);
                var property = options.GetType().GetProperty("LibraryScope");
                if (property?.PropertyType != typeof(string) || !property.CanWrite)
                    throw new InvalidOperationException("神医版本不支持媒体库范围联动。");
                var persist = options.GetType().GetProperty("PersistMediaInfoMode")?.GetValue(options)?.ToString();
                if (string.Equals(persist, "Restore", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("神医当前为仅还原模式，请先在神医中关闭仅还原，再运行补齐。");
                var scope = string.Join(",", libraryIds.Distinct(StringComparer.Ordinal));
                property.SetValue(options, scope);
                if (!PrepareLibraryScopeForSave(options, scope, out var error))
                    throw new InvalidOperationException(error);
                set.Invoke(store, new[] { options });
                var applied = get.Invoke(store, null);
                var actual = applied == null ? null : (string)property.GetValue(applied);
                if (applied == null || !string.Equals(scope, actual, StringComparison.Ordinal))
                {
                    // A rejected scope must never be followed by executing a native task:
                    // empty scope means ALL to Pro. Best-effort restore unrelated user settings.
                    try
                    {
                        var repair = CloneOptions(current);
                        var originalScope = (string)property.GetValue(current) ?? "";
                        if (PrepareLibraryScopeForSave(repair, originalScope, out _)) set.Invoke(store, new[] { repair });
                    }
                    catch (Exception ex) { _logger.ErrorException("Unable to restore native task settings.", ex); }
                    throw new InvalidOperationException("神医未保留所选媒体库，已停止启动任务，防止误跑全库。");
                }
            }
        }

        // Empty scope is intentional ONLY for per-item native catchup. Never use
        // this method to launch a scheduled task (empty task scope means all libraries).
        internal void EnsureCatchupLibraryScope()
        {
            lock (_sync)
            {
                var original = ReadLibraryScope(true);
                if (original == "") return;
                if (!RestoreTaskLibraryScope("", original) || ReadLibraryScope(true) != "")
                    throw new InvalidOperationException("未能清空神医媒体库范围，未投递追更；请确认神医媒体库全部未勾选。");
            }
        }

        internal bool RestoreTaskLibraryScope(string original, string temporary, bool repairUnverified = false)
        {
            lock (_sync)
            {
                var store = GetStore() ?? throw new InvalidOperationException("神医设置尚未就绪。");
                var get = FindMethod(store.GetType(), "GetOptions", 0);
                var set = FindMethod(store.GetType(), "SetOptions", 1);
                if (get == null || set == null) throw new InvalidOperationException("神医设置接口不兼容。");
                var current = get.Invoke(store, null) ?? throw new InvalidOperationException("神医设置尚未就绪。");
                var property = current.GetType().GetProperty("LibraryScope");
                if (property?.PropertyType != typeof(string) || !property.CanWrite)
                    throw new InvalidOperationException("神医媒体库范围接口不兼容。");
                var actual = (string)property.GetValue(current) ?? "";
                if (string.Equals(actual, original, StringComparison.Ordinal)) return true;
                // A later manual selection takes precedence over our temporary selection.
                if (!repairUnverified && !string.Equals(actual, temporary, StringComparison.Ordinal)) return false;
                var options = CloneOptions(current);
                property.SetValue(options, original);
                if (!PrepareLibraryScopeForSave(options, original, out var error)) throw new InvalidOperationException(error);
                set.Invoke(store, new[] { options });
                var applied = get.Invoke(store, null);
                if (applied == null || !string.Equals((string)property.GetValue(applied) ?? "", original, StringComparison.Ordinal))
                    throw new InvalidOperationException("神医未保留恢复后的媒体库范围，将稍后重试。");
                return true;
            }
        }

        private object GetStore()
        {
            if (_cachedStore != null)
            {
                return _cachedStore;
            }

            var plugin = _applicationHost.Plugins.FirstOrDefault(IsStrmAssistantPro);
            if (plugin == null)
            {
                return null;
            }

            var roots = new List<object> { plugin };
            var controllersProperty = plugin.GetType().GetProperty(
                "UIPageControllers",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            if (controllersProperty != null)
            {
                try
                {
                    if (controllersProperty.GetValue(plugin) is IEnumerable controllers)
                    {
                        roots.AddRange(controllers.Cast<object>().Where(value => value != null));
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warn("Unable to enumerate StrmAssistant UI controllers: {0}", ex.Message);
                }
            }

            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (var root in roots)
            {
                var result = FindStoreInObjectGraph(root, 0, visited);
                if (result != null)
                {
                    _cachedStore = result;
                    return result;
                }
            }

            var assembly = plugin.GetType().Assembly;
            foreach (var type in SafeGetTypes(assembly))
            {
                foreach (var field in GetAllFields(type, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    try
                    {
                        var value = field.GetValue(null);
                        var result = FindStoreInObjectGraph(value, 0, visited);
                        if (result != null)
                        {
                            _cachedStore = result;
                            return result;
                        }
                    }
                    catch
                    {
                        // Some obfuscated static fields throw while their owner is still initializing.
                    }
                }
            }

            return null;
        }

        private object FindStoreInObjectGraph(object value, int depth, HashSet<object> visited)
        {
            if (value == null || depth > 5 || value is string || value.GetType().IsPrimitive)
            {
                return null;
            }

            if (!visited.Add(value))
            {
                return null;
            }

            if (IsMediaInfoStore(value.GetType()))
            {
                return value;
            }

            if (value is IEnumerable enumerable && !(value is IDictionary))
            {
                try
                {
                    foreach (var item in enumerable)
                    {
                        var found = FindStoreInObjectGraph(item, depth + 1, visited);
                        if (found != null)
                        {
                            return found;
                        }
                    }
                }
                catch
                {
                    // Ignore lazy enumerables which cannot be evaluated in this context.
                }
            }

            var assemblyName = value.GetType().Assembly.GetName().Name ?? string.Empty;
            if (!assemblyName.StartsWith("StrmAssistant", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            foreach (var field in GetAllFields(value.GetType(), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                try
                {
                    var found = FindStoreInObjectGraph(field.GetValue(value), depth + 1, visited);
                    if (found != null)
                    {
                        return found;
                    }
                }
                catch
                {
                    // Ignore inaccessible or runtime-generated fields.
                }
            }

            return null;
        }

        private static bool IsMediaInfoStore(Type type)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                if (!current.IsGenericType)
                {
                    continue;
                }

                var definition = current.GetGenericTypeDefinition();
                var arguments = current.GetGenericArguments();
                if (string.Equals(definition.FullName, StoreTypeName, StringComparison.Ordinal) &&
                    arguments.Length == 1 &&
                    string.Equals(arguments[0].FullName, MediaInfoOptionsTypeName, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsStrmAssistantPro(MediaBrowser.Common.Plugins.IPlugin plugin)
        {
            var assemblyName = plugin.GetType().Assembly.GetName().Name ?? string.Empty;
            return assemblyName.Equals("StrmAssistantPro", StringComparison.OrdinalIgnoreCase) ||
                   plugin.GetType().Assembly.GetType(MediaInfoOptionsTypeName) != null;
        }

        private static List<string> ParseFeatures(string value)
        {
            return (value ?? string.Empty)
                .Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(feature => feature.Trim())
                .Where(feature => feature.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        private static bool PrepareLibraryScopeForSave(object options, string preservedScope, out string detail)
        {
            detail = string.Empty;
            if (preservedScope == null || preservedScope.Length == 0)
            {
                return true;
            }

            var libraryListProperty = options.GetType().GetProperty("LibraryList");
            if (libraryListProperty == null || !libraryListProperty.CanRead ||
                !libraryListProperty.CanWrite || !typeof(IList).IsAssignableFrom(libraryListProperty.PropertyType))
            {
                detail = "Cannot safely preserve StrmAssistant LibraryScope because LibraryList is unavailable. " +
                         "Mode switching was not attempted.";
                return false;
            }

            var elementType = libraryListProperty.PropertyType.IsGenericType
                ? libraryListProperty.PropertyType.GetGenericArguments().FirstOrDefault()
                : null;
            var valueProperty = elementType?.GetProperty("Value");
            if (elementType == null || valueProperty == null || !valueProperty.CanRead || !valueProperty.CanWrite ||
                valueProperty.PropertyType != typeof(string))
            {
                detail = "Cannot safely preserve StrmAssistant LibraryScope because LibraryList items are incompatible. " +
                         "Mode switching was not attempted.";
                return false;
            }

            IList safeList;
            try
            {
                safeList = (IList)Activator.CreateInstance(libraryListProperty.PropertyType);
            }
            catch (Exception ex)
            {
                detail = "Cannot create a safe StrmAssistant LibraryList copy: " + ex.Message;
                return false;
            }

            if (libraryListProperty.GetValue(options) is IEnumerable existingItems)
            {
                foreach (var existingItem in existingItems)
                {
                    if (existingItem != null)
                    {
                        safeList.Add(existingItem);
                    }
                }
            }

            var existingValues = new HashSet<string>(
                safeList.Cast<object>()
                    .Where(item => item != null)
                    .Select(item => (string)valueProperty.GetValue(item))
                    .Where(value => !string.IsNullOrWhiteSpace(value)),
                StringComparer.Ordinal);

            var nameProperty = elementType.GetProperty("Name");
            foreach (var libraryId in preservedScope
                         .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                         .Select(value => value.Trim())
                         .Where(value => value.Length > 0)
                         .Distinct(StringComparer.Ordinal))
            {
                if (existingValues.Contains(libraryId))
                {
                    continue;
                }

                object option;
                try
                {
                    option = Activator.CreateInstance(elementType);
                    valueProperty.SetValue(option, libraryId);
                    if (nameProperty != null && nameProperty.CanWrite && nameProperty.PropertyType == typeof(string))
                    {
                        nameProperty.SetValue(option, libraryId);
                    }

                    safeList.Add(option);
                    existingValues.Add(libraryId);
                }
                catch (Exception ex)
                {
                    detail = "Cannot add a protected StrmAssistant LibraryScope entry: " + ex.Message;
                    return false;
                }
            }

            libraryListProperty.SetValue(options, safeList);
            return true;
        }

        private static object CloneOptions(object options)
        {
            var memberwiseClone = typeof(object).GetMethod(
                "MemberwiseClone",
                BindingFlags.Instance | BindingFlags.NonPublic);

            if (memberwiseClone == null)
            {
                throw new MissingMethodException(typeof(object).FullName, "MemberwiseClone");
            }

            return memberwiseClone.Invoke(options, null);
        }

        private static MethodInfo FindMethod(Type type, string name, int parameterCount)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                var method = current.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .FirstOrDefault(candidate => candidate.Name == name &&
                                                 candidate.GetParameters().Length == parameterCount);
                if (method != null)
                {
                    return method;
                }
            }

            return null;
        }

        private static IEnumerable<FieldInfo> GetAllFields(Type type, BindingFlags flags)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                foreach (var field in current.GetFields(flags | BindingFlags.DeclaredOnly))
                {
                    yield return field;
                }
            }
        }

        private static IEnumerable<Type> SafeGetTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.Where(type => type != null);
            }
        }

        private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();

            public new bool Equals(object left, object right)
            {
                return ReferenceEquals(left, right);
            }

            public int GetHashCode(object value)
            {
                return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
            }
        }
    }
}
