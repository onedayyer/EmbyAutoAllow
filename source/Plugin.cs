using System;
using System.Collections.Generic;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

namespace EmbyAutoAllow
{
    public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer,
            IJsonSerializer jsonSerializer, ILogManager logManager, ITaskManager taskManager)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
            Updater = new PluginUpdater(applicationPaths, jsonSerializer,
                logManager.GetLogger("EmbyAutoAllow"), taskManager: taskManager);
        }

        public static Plugin Instance { get; private set; }

        internal PluginUpdater Updater { get; private set; }

        public override string Name => "媒体封面助手";

        public override string Description => "指定媒体库新入库自动放行与只读媒体健康检查；旧项目补齐搭配神医 Pro 计划任务使用。";

        public override Guid Id => Guid.Parse("b64f5ba4-1d10-4af8-9352-cd0d4ed936c1");

        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo
                {
                    Name = "EmbyAutoAllow",
                    EmbeddedResourcePath = GetType().Namespace + ".Web.configPage.html",
                    DisplayName = Name,
                    EnableInMainMenu = Configuration.ShowInAdvancedMenu,
                    MenuSection = "advanced",
                    MenuIcon = "photo_library",
                    IsMainConfigPage = true
                },
                new PluginPageInfo
                {
                    Name = "EmbyAutoAllowJs",
                    EmbeddedResourcePath = GetType().Namespace + ".Web.configPage.js",
                    IsMainConfigPage = false
                }
            };
        }
    }
}
