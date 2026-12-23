using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace GlobalWarehouse
{
    /// <summary>
    /// Optional integration with the Keybind Framework. When the framework is
    /// installed, the window toggle appears in the game's Settings -> Mod
    /// keybinds tab and can be rebound. When it is absent, F8 is used.
    /// </summary>
    internal static class GlobalWarehouseKeybinds
    {
        public const string ModId = "GlobalWarehouse";
        public const string ToggleWindowId = "GlobalWarehouse_ToggleWindow";
        private const string DisplayName = "Global Warehouse";
        private const string Sep = "~|~";

        private static MethodInfo s_getCombo;
        private static MethodInfo s_getComboSecondary;
        private static bool s_initialized;
        private static bool s_altGrArmed;

        public static void Register()
        {
            if (s_initialized)
            {
                return;
            }

            s_initialized = true;
            try
            {
                Type apiType = null;
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    apiType = asm.GetType("KeybindFramework.KeybindFrameworkApi");
                    if (apiType != null)
                    {
                        break;
                    }
                }

                if (apiType == null)
                {
                    return;
                }

                s_getCombo = apiType.GetMethod("GetCombo", new[] { typeof(string), typeof(string) });
                s_getComboSecondary = apiType.GetMethod("GetComboSecondary", new[] { typeof(string), typeof(string) });
                MethodInfo reg = apiType.GetMethod(
                    "RegisterRaw", new[] { typeof(string), typeof(string), typeof(string[]) });
                if (reg == null)
                {
                    return;
                }

                string row = string.Join(Sep, new[]
                {
                    ToggleWindowId,
                    "Toggle global warehouse window",
                    "Discrete",
                    "F8",
                    "",
                    "Windows",
                    "",
                    "Open or close the global virtual warehouse window."
                });
                reg.Invoke(null, new object[] { ModId, DisplayName, new[] { row } });
            }
            catch (Exception ex)
            {
                Mafi.Log.Warning("[GlobalWarehouse] keybind framework registration failed: " + ex.Message);
            }
        }

        private static string ComboFor(string id, string fallbackDefault)
        {
            try
            {
                if (s_getCombo != null)
                {
                    string c = s_getCombo.Invoke(null, new object[] { ModId, id }) as string;
                    if (!string.IsNullOrEmpty(c))
                    {
                        return c;
                    }
                }
            }
            catch
            {
            }

            return fallbackDefault;
        }

        private static string SecondaryComboFor(string id)
        {
            try
            {
                if (s_getComboSecondary != null)
                {
                    string c = s_getComboSecondary.Invoke(null, new object[] { ModId, id }) as string;
                    if (!string.IsNullOrEmpty(c))
                    {
                        return c;
                    }
                }
            }
            catch
            {
            }

            return "None";
        }

        private static bool IsModifierKey(KeyCode k)
        {
            switch (k)
            {
                case KeyCode.LeftControl:
                case KeyCode.RightControl:
                case KeyCode.LeftShift:
                case KeyCode.RightShift:
                case KeyCode.LeftAlt:
                case KeyCode.RightAlt:
                case KeyCode.AltGr:
                    return true;
                default:
                    return false;
            }
        }

        private static bool AltGrDown()
        {
            try
            {
                return Input.GetKey(KeyCode.AltGr);
            }
            catch
            {
                return false;
            }
        }

        private static bool AltGrPressed()
        {
            try
            {
                return Input.GetKeyDown(KeyCode.AltGr);
            }
            catch
            {
                return false;
            }
        }

        private static bool RightAltDown()
        {
            if (Input.GetKey(KeyCode.RightAlt))
            {
                return true;
            }

            if (!AltGrDown())
            {
                s_altGrArmed = false;
                return false;
            }

            if (Input.GetKey(KeyCode.LeftAlt))
            {
                s_altGrArmed = false;
                return false;
            }

            if (AltGrPressed())
            {
                s_altGrArmed = true;
            }

            return s_altGrArmed;
        }

        private static bool LeftCtrlMatches(bool required)
        {
            bool down = Input.GetKey(KeyCode.LeftControl);
            if (down && RightAltDown())
            {
                return true;
            }

            return required == down;
        }

        private static bool ModifiersHeldExactly(List<KeyCode> mods)
        {
            bool wantLCtrl = false;
            bool wantRCtrl = false;
            bool wantLShift = false;
            bool wantRShift = false;
            bool wantLAlt = false;
            bool wantRAlt = false;
            foreach (KeyCode m in mods)
            {
                switch (m)
                {
                    case KeyCode.AltGr:
                        wantRAlt = true;
                        break;
                    case KeyCode.LeftControl:
                        wantLCtrl = true;
                        break;
                    case KeyCode.RightControl:
                        wantRCtrl = true;
                        break;
                    case KeyCode.LeftShift:
                        wantLShift = true;
                        break;
                    case KeyCode.RightShift:
                        wantRShift = true;
                        break;
                    case KeyCode.LeftAlt:
                        wantLAlt = true;
                        break;
                    case KeyCode.RightAlt:
                        wantRAlt = true;
                        break;
                }
            }

            return LeftCtrlMatches(wantLCtrl)
                   && wantRCtrl == Input.GetKey(KeyCode.RightControl)
                   && wantLShift == Input.GetKey(KeyCode.LeftShift)
                   && wantRShift == Input.GetKey(KeyCode.RightShift)
                   && wantLAlt == Input.GetKey(KeyCode.LeftAlt)
                   && wantRAlt == RightAltDown();
        }

        private static bool ComboPressed(string combo)
        {
            if (string.IsNullOrWhiteSpace(combo) || combo.Trim() == "None")
            {
                return false;
            }

            KeyCode mainKey = KeyCode.None;
            var mods = new List<KeyCode>();
            foreach (string token in combo.Split('+'))
            {
                string t = token.Trim();
                if (t.Length == 0 || t == "None")
                {
                    continue;
                }

                KeyCode key;
                if (!Enum.TryParse<KeyCode>(t, out key))
                {
                    continue;
                }

                if (IsModifierKey(key))
                {
                    mods.Add(key);
                }
                else
                {
                    mainKey = key;
                }
            }

            if (mainKey == KeyCode.None)
            {
                return false;
            }

            if (!ModifiersHeldExactly(mods))
            {
                return false;
            }

            return Input.GetKeyDown(mainKey);
        }

        public static bool IsPressed(string id, string defaultCombo)
        {
            object capturing = AppDomain.CurrentDomain.GetData("MoriPP_KeybindCapturingFrame");
            if (capturing is int)
            {
                return false;
            }

            if (!s_initialized)
            {
                Register();
            }

            if (ComboPressed(ComboFor(id, defaultCombo)))
            {
                return true;
            }

            return ComboPressed(SecondaryComboFor(id));
        }
    }
}
