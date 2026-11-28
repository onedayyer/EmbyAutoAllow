using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;

namespace EmbyAutoAllow
{
    public sealed class NativeCatchupState
    {
        public bool Supported { get; set; }
        public bool WorkerRunning { get; set; }
        public bool Busy { get; set; }
        public long[] QueuedIds { get; set; } = Array.Empty<long>();
        public string Error { get; set; }
    }

    public interface INativeCatchupAccess
    {
        NativeCatchupState Read();
        bool Submit(BaseItem item);
    }

    // Private interop is pinned to the exact inspected binary. Never guess an obfuscated field
    // from its order or enqueue into an arbitrary ConcurrentQueue on an unknown build.
    internal sealed class NativeCatchupAccess : INativeCatchupAccess
    {
        internal const string SupportedSha256 = "9acf48e7f7e2c532973a995bb6c95fe6d2a3cf7a7f26f5bfb69467877084cf35";
        internal static readonly Guid SupportedMvid = new Guid("33380dee-3fb2-41d0-a4fe-8c3ff963c8f6");
        private FieldInfo _queue, _worker, _busy, _item;
        private MethodInfo _initialize, _enqueue, _snapshot;
        private ConstructorInfo _create;

        internal NativeCatchupAccess(Assembly assembly) : this(assembly, null) { }

        internal NativeCatchupAccess(Assembly assembly, string pluginAssemblyFilePath)
        {
            if (assembly == null || assembly.GetName().Name != "StrmAssistantPro" ||
                assembly.GetName().Version != new Version(3, 0, 0, 56) || assembly.ManifestModule.ModuleVersionId != SupportedMvid)
                throw new InvalidOperationException("神医原生追更接口尚不兼容当前版本；当前仅核验了 Pro 3.0.0.56 的指定构建。");
            VerifyAssemblyFile(assembly, pluginAssemblyFilePath, SupportedSha256);
            var module = assembly.ManifestModule;
            Bind(module.ResolveField(0x04001188), module.ResolveField(0x0400118c), module.ResolveField(0x0400118f),
                module.ResolveField(0x04001193), (MethodInfo)module.ResolveMethod(0x06001a2b), (ConstructorInfo)module.ResolveMethod(0x06001a3d));
        }

        // Emby can load plugins from a byte array: Assembly.Location is then empty.
        // IPlugin.AssemblyFilePath is the host's registered on-disk path, not a media path.
        internal static void VerifyAssemblyFile(Assembly assembly, string pluginAssemblyFilePath, string expectedSha256)
        {
            var location = assembly.Location;
            var path = !string.IsNullOrWhiteSpace(location) ? location : pluginAssemblyFilePath;
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidOperationException("神医以内存方式加载，且 Emby 未提供神医插件文件路径；无法校验原生追更接口，请重启 Emby 后重试。");
            if (!Path.IsPathRooted(path))
                throw new InvalidOperationException("Emby 提供的神医插件文件路径不是绝对路径，无法校验原生追更接口。");
            try
            {
                using (var file = File.OpenRead(path))
                using (var sha = SHA256.Create())
                    if (!string.Equals(BitConverter.ToString(sha.ComputeHash(file)).Replace("-", ""), expectedSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("神医文件校验与已核验构建不一致，停止投递追更；若刚更新神医，请完成重启后重试。");
            }
            catch (IOException ex)
            { throw new InvalidOperationException("无法读取神医插件文件进行追更校验：" + ex.Message, ex); }
            catch (UnauthorizedAccessException ex)
            { throw new InvalidOperationException("没有权限读取神医插件文件进行追更校验：" + ex.Message, ex); }
        }

        internal NativeCatchupAccess(FieldInfo queue, FieldInfo worker, FieldInfo busy, FieldInfo item, MethodInfo initialize, ConstructorInfo create)
        { Bind(queue, worker, busy, item, initialize, create); }

        private void Bind(FieldInfo queue, FieldInfo worker, FieldInfo busy, FieldInfo item, MethodInfo initialize, ConstructorInfo create)
        {
            _queue = queue; _worker = worker; _busy = busy; _item = item; _initialize = initialize; _create = create;
            var type = _queue.FieldType;
            if (!_queue.IsStatic || !type.IsGenericType || type.GetGenericTypeDefinition() != typeof(System.Collections.Concurrent.ConcurrentQueue<>) ||
                type.GetGenericArguments()[0] != _create.DeclaringType || _item.DeclaringType != _create.DeclaringType ||
                _item.FieldType != typeof(BaseItem) || !_worker.IsStatic || _worker.FieldType != typeof(Task) ||
                !_busy.IsStatic || _busy.FieldType != typeof(bool) || !_initialize.IsStatic ||
                _initialize.ReturnType != typeof(void) || _initialize.GetParameters().Length != 0 ||
                !_create.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(BaseItem) }))
                throw new InvalidOperationException("神医原生追更接口签名校验失败，未提交任何媒体。");
            _enqueue = type.GetMethod("Enqueue", new[] { _create.DeclaringType });
            _snapshot = type.GetMethod("ToArray", Type.EmptyTypes);
            if (_enqueue == null || _snapshot == null || _enqueue.ReturnType != typeof(void) ||
                _snapshot.ReturnType != _create.DeclaringType.MakeArrayType())
                throw new InvalidOperationException("神医原生追更队列方法校验失败，未提交任何媒体。");
        }

        public NativeCatchupState Read()
        {
            var queue = _queue.GetValue(null) ?? throw new InvalidOperationException("神医追更队列尚未初始化。");
            var entries = (IEnumerable)_snapshot.Invoke(queue, null);
            var worker = _worker.GetValue(null) as Task;
            return new NativeCatchupState { Supported = true, WorkerRunning = worker != null && !worker.IsCompleted,
                Busy = (bool)_busy.GetValue(null), QueuedIds = entries.Cast<object>().Select(v => ((BaseItem)_item.GetValue(v)).InternalId).ToArray() };
        }

        public bool Submit(BaseItem item)
        {
            if (!(item is Video)) throw new InvalidOperationException("仅向神医媒体信息追更队列投递视频。");
            var before = Read();
            if (!before.WorkerRunning) _initialize.Invoke(null, null);
            if (!Read().WorkerRunning) throw new InvalidOperationException("未能启动神医原生媒体信息追更处理线程。");
            if (before.QueuedIds.Contains(item.InternalId)) return false;
            _enqueue.Invoke(_queue.GetValue(null), new[] { _create.Invoke(new object[] { item }) });
            return true;
        }
    }
}
