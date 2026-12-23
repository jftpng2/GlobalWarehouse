using System;
using System.Collections.Generic;
using System.Reflection;
using Mafi;
using Mafi.Core.Products;
using Mafi.Localization;
using Mafi.Unity.UiToolkit;
using Mafi.Unity.UiToolkit.Component;
using Mafi.Unity.UiToolkit.Library;
using UnityEngine;

namespace GlobalWarehouse
{
    /// <summary>
    /// Small in-game window listing every product currently held in the
    /// global virtual warehouse. Toggled with F8 (or the keybind configured
    /// through Keybind Framework when it is installed).
    /// </summary>
    public sealed class GlobalWarehouseUiHost : MonoBehaviour
    {
        private const float WindowWidth = 420f;
        private const float WindowHeight = 600f;
        private const float ListHeight = 460f;
        private const float RowGap = 4f;
        private const float IconSize = 26f;
        private const float QtyWidth = 110f;

        private WarehouseService m_service;
        private UiRoot m_root;
        private Window m_window;
        private Label m_summary;
        private ScrollColumn m_list;
        private long m_seenRevision = -1;
        private int m_seenTechCount = -1;

        public static GlobalWarehouseUiHost Create(WarehouseService service, DependencyResolver resolver)
        {
            try
            {
                UiRoot root = resolver.Resolve<UiRoot>();
                if (root == null)
                {
                    Log.Warning("[GlobalWarehouse] UiRoot is null; UI window disabled");
                    return null;
                }

                var go = new GameObject("GlobalWarehouseUiHost");
                DontDestroyOnLoad(go);
                GlobalWarehouseUiHost host = go.AddComponent<GlobalWarehouseUiHost>();
                host.m_service = service;
                host.m_root = root;
                host.BuildWindow();
                return host;
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] UI setup failed: " + ex.Message);
                return null;
            }
        }

        private void BuildWindow()
        {
            m_window = new Window(new LocStrFormatted("全局虚拟仓库"), true);
            m_window.WindowSize(new Px(WindowWidth), new Px(WindowHeight));
            m_window.MakeMovableAndEnablePositionSaving();

            m_summary = new Label(new LocStrFormatted("仓库为空"));
            m_summary.MarginBottom(new Px(6f));
            m_window.Body.Add(m_summary);

            m_list = new ScrollColumn();
            m_list.Height(new Px(ListHeight));
            m_window.Body.Add(m_list);
        }

        private void Update()
        {
            if (m_window == null)
            {
                return;
            }

            if (GlobalWarehouseKeybinds.IsPressed(GlobalWarehouseKeybinds.ToggleWindowId, "F8"))
            {
                ToggleWindow();
            }

            if (m_window.IsOpen)
            {
                RefreshIfNeeded();
            }
        }

        private void ToggleWindow()
        {
            if (m_window.IsOpen)
            {
                m_window.Close();
                return;
            }

            m_window.Open(m_root);
            m_window.BringToFront();
            m_seenRevision = -1;
            m_seenTechCount = -1;
            RefreshIfNeeded();
        }

        private void RefreshIfNeeded()
        {
            if (m_service == null)
            {
                return;
            }

            long revision = m_service.PoolRevision;
            int techCount = m_service.GetUnlockedStorageTechCount();
            if (revision == m_seenRevision && techCount == m_seenTechCount)
            {
                return;
            }

            m_seenRevision = revision;
            m_seenTechCount = techCount;
            RebuildList();
        }

        private void RebuildList()
        {
            List<KeyValuePair<ProductProto, long>> snapshot = m_service.GetPoolSnapshot();
            long total = m_service.TotalPooledQuantity;

            long perProductLimit = m_service.GetMaxPerProduct();
            string limitText = perProductLimit > 0
                ? "单种上限 " + perProductLimit
                : "单种数量无限制";
            SetLabelText(m_summary, "共 " + snapshot.Count + " 种物品，总量 " + total + "；" + limitText);
            m_list.Clear();

            if (snapshot.Count == 0)
            {
                m_list.Add(new Label(new LocStrFormatted("仓库为空")));
                return;
            }

            for (int i = 0; i < snapshot.Count; i++)
            {
                KeyValuePair<ProductProto, long> kv = snapshot[i];
                var row = new Row(new Px(RowGap));
                row.Add(new Icon(kv.Key, true, true).Size(new Px(IconSize)).MarginRight(new Px(6f)));
                row.Add(new Label(kv.Key.Strings.Name).FlexGrow(1f));
                row.Add(new Label(new LocStrFormatted(kv.Value.ToString())).Width(new Px(QtyWidth)));
                m_list.Add(row);
            }
        }

        private static void SetLabelText(Label label, string text)
        {
            // UiComponent<T>.Element is protected; label text is not exposed by a public setter.
            PropertyInfo elementProp = label.GetType().BaseType.GetProperty(
                "Element", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (elementProp == null)
            {
                return;
            }

            object element = elementProp.GetValue(label, null);
            if (element == null)
            {
                return;
            }

            PropertyInfo textProp = element.GetType().GetProperty("text", BindingFlags.Instance | BindingFlags.Public);
            if (textProp != null)
            {
                textProp.SetValue(element, text, null);
            }
        }

        public void DisposeHost()
        {
            try
            {
                if (m_window != null && m_window.IsOpen)
                {
                    m_window.Close();
                }
            }
            catch
            {
            }

            Destroy(gameObject);
        }

        private void OnDestroy()
        {
            m_window = null;
            m_service = null;
        }
    }
}
