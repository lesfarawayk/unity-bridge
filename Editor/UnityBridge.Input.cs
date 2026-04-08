using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityBridge;
using UnityEditor;
using UnityEngine;

namespace Editor
{
    /// <summary>
    /// Input simulation commands: click (mouse at coordinates) and key (keyboard).
    /// Uses BridgeInputReceiver (runtime MonoBehaviour) to process input in Play Mode.
    /// The receiver is auto-injected when Play Mode starts.
    ///
    /// Flow: Editor enqueues command → BridgeInputReceiver processes in Update() →
    /// Editor polls for result in InputUpdate() → writes response.md
    /// </summary>
    public static partial class UnityBridge
    {
        #region Input State

        private static bool _inputUpdateSubscribed;
        private static bool _inputPending;
        private static string _inputCommandType; // "click" or "key"
        private static float _inputX, _inputY;
        private static int _inputButton;
        private static string _inputKeyName;

        // Key hold state
        private static bool _keyHoldPending;
        private static KeyCode _keyHoldKeyCode;
        private static double _keyHoldReleaseTime;

        // Common key name aliases
        private static readonly Dictionary<string, KeyCode> KeyAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            { "space", KeyCode.Space },
            { "enter", KeyCode.Return },
            { "return", KeyCode.Return },
            { "escape", KeyCode.Escape },
            { "esc", KeyCode.Escape },
            { "tab", KeyCode.Tab },
            { "backspace", KeyCode.Backspace },
            { "delete", KeyCode.Delete },
            { "del", KeyCode.Delete },
            { "up", KeyCode.UpArrow },
            { "down", KeyCode.DownArrow },
            { "left", KeyCode.LeftArrow },
            { "right", KeyCode.RightArrow },
            { "shift", KeyCode.LeftShift },
            { "lshift", KeyCode.LeftShift },
            { "rshift", KeyCode.RightShift },
            { "ctrl", KeyCode.LeftControl },
            { "control", KeyCode.LeftControl },
            { "lctrl", KeyCode.LeftControl },
            { "rctrl", KeyCode.RightControl },
            { "alt", KeyCode.LeftAlt },
            { "lalt", KeyCode.LeftAlt },
            { "ralt", KeyCode.RightAlt },
            // Letters (single char)
            { "a", KeyCode.A }, { "b", KeyCode.B }, { "c", KeyCode.C }, { "d", KeyCode.D },
            { "e", KeyCode.E }, { "f", KeyCode.F }, { "g", KeyCode.G }, { "h", KeyCode.H },
            { "i", KeyCode.I }, { "j", KeyCode.J }, { "k", KeyCode.K }, { "l", KeyCode.L },
            { "m", KeyCode.M }, { "n", KeyCode.N }, { "o", KeyCode.O }, { "p", KeyCode.P },
            { "q", KeyCode.Q }, { "r", KeyCode.R }, { "s", KeyCode.S }, { "t", KeyCode.T },
            { "u", KeyCode.U }, { "v", KeyCode.V }, { "w", KeyCode.W }, { "x", KeyCode.X },
            { "y", KeyCode.Y }, { "z", KeyCode.Z },
            // Numbers
            { "0", KeyCode.Alpha0 }, { "1", KeyCode.Alpha1 }, { "2", KeyCode.Alpha2 },
            { "3", KeyCode.Alpha3 }, { "4", KeyCode.Alpha4 }, { "5", KeyCode.Alpha5 },
            { "6", KeyCode.Alpha6 }, { "7", KeyCode.Alpha7 }, { "8", KeyCode.Alpha8 },
            { "9", KeyCode.Alpha9 },
            // F keys
            { "f1", KeyCode.F1 }, { "f2", KeyCode.F2 }, { "f3", KeyCode.F3 },
            { "f4", KeyCode.F4 }, { "f5", KeyCode.F5 }, { "f6", KeyCode.F6 },
            { "f7", KeyCode.F7 }, { "f8", KeyCode.F8 }, { "f9", KeyCode.F9 },
            { "f10", KeyCode.F10 }, { "f11", KeyCode.F11 }, { "f12", KeyCode.F12 },
        };

        #endregion

        #region Initialization

        /// <summary>
        /// Called from UnityBridge static constructor. Sets up Play Mode monitoring
        /// for auto-injecting BridgeInputReceiver.
        /// </summary>
        static partial void InitializeInput()
        {
            EditorApplication.playModeStateChanged += OnInputPlayModeChanged;
        }

        private static void OnInputPlayModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredPlayMode)
            {
                InjectInputReceiver();
            }
            else if (state == PlayModeStateChange.ExitingPlayMode)
            {
                _inputPending = false;
                _keyHoldPending = false;
                BridgeInputReceiver.PendingCommands.Clear();
                BridgeInputReceiver.ResultReady = false;
                UnsubscribeInputUpdate();
            }
        }

        private static void InjectInputReceiver()
        {
            // Check if one already exists (e.g., from DontDestroyOnLoad)
            var existing = UnityEngine.Object.FindAnyObjectByType<BridgeInputReceiver>();
            if (existing != null) return;

            var go = new GameObject("[BridgeInputReceiver]")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            go.AddComponent<BridgeInputReceiver>();
            Debug.Log("[UnityBridge] Injected BridgeInputReceiver into Play Mode scene");
        }

        #endregion

        #region Command Handlers

        private static string HandleClick(BridgeRequest request)
        {
            if (!EditorApplication.isPlaying)
                return "Error: click requires Play Mode. Use `play` to enter.";

            if (_inputPending)
                return "Error: Another input command is in progress. Wait for it to complete.";

            // Screen coordinates from agent are top-left origin. Convert to Unity bottom-left.
            var screenHeight = Camera.main != null ? Camera.main.pixelHeight : Screen.height;
            var unityX = request.x;
            var unityY = screenHeight - request.y;

            _inputPending = true;
            _inputCommandType = "click";
            _inputX = request.x; // store agent coords for response
            _inputY = request.y;
            _inputButton = request.button;

            BridgeInputReceiver.ResultReady = false;
            BridgeInputReceiver.PendingCommands.Enqueue(new BridgeInputReceiver.InputCommand
            {
                Type = BridgeInputReceiver.CommandType.Click,
                X = unityX,
                Y = unityY,
                Button = request.button
            });

            SubscribeInputUpdate();
            Debug.Log($"[UnityBridge] click: ({request.x}, {request.y}) button={request.button}");
            return null; // async — response written by InputUpdate
        }

        private static string HandleKey(BridgeRequest request)
        {
            if (!EditorApplication.isPlaying)
                return "Error: key requires Play Mode. Use `play` to enter.";

            if (_inputPending)
                return "Error: Another input command is in progress. Wait for it to complete.";

            var keyName = request.key;
            if (string.IsNullOrEmpty(keyName))
                return "Error: key required. Example: {\"type\": \"key\", \"key\": \"space\"}";

            // Resolve key name to KeyCode
            KeyCode keyCode;
            if (KeyAliases.TryGetValue(keyName, out var aliased))
            {
                keyCode = aliased;
            }
            else if (!Enum.TryParse<KeyCode>(keyName, true, out keyCode))
            {
                return $"Error: Unknown key: `{keyName}`\nExamples: space, w, a, s, d, enter, escape, up, down, left, right, f1-f12";
            }

            _inputPending = true;
            _inputCommandType = "key";
            _inputKeyName = keyName;

            BridgeInputReceiver.ResultReady = false;

            // Enqueue key down
            BridgeInputReceiver.PendingCommands.Enqueue(new BridgeInputReceiver.InputCommand
            {
                Type = BridgeInputReceiver.CommandType.KeyDown,
                Key = keyCode
            });

            // Schedule key up
            var duration = request.duration > 0 ? request.duration : 0;
            if (duration > 0)
            {
                // Hold: schedule release after duration
                _keyHoldPending = true;
                _keyHoldKeyCode = keyCode;
                _keyHoldReleaseTime = EditorApplication.timeSinceStartup + duration / 1000.0;
            }
            else
            {
                // Single press: release on next frame (enqueue immediately, receiver processes one per frame)
                BridgeInputReceiver.PendingCommands.Enqueue(new BridgeInputReceiver.InputCommand
                {
                    Type = BridgeInputReceiver.CommandType.KeyUp,
                    Key = keyCode
                });
            }

            SubscribeInputUpdate();
            Debug.Log($"[UnityBridge] key: {keyName} (KeyCode={keyCode}, duration={duration}ms)");
            return null; // async — response written by InputUpdate
        }

        #endregion

        #region Update Loop

        private static void SubscribeInputUpdate()
        {
            if (_inputUpdateSubscribed) return;
            _inputUpdateSubscribed = true;
            EditorApplication.update += InputUpdate;
        }

        private static void UnsubscribeInputUpdate()
        {
            _inputUpdateSubscribed = false;
            EditorApplication.update -= InputUpdate;
        }

        /// <summary>
        /// Polls for input command completion. Called from EditorApplication.update.
        /// </summary>
        private static void InputUpdate()
        {
            if (!_inputPending)
            {
                UnsubscribeInputUpdate();
                return;
            }

            // Handle key hold release timing
            if (_keyHoldPending && EditorApplication.timeSinceStartup >= _keyHoldReleaseTime)
            {
                _keyHoldPending = false;
                BridgeInputReceiver.PendingCommands.Enqueue(new BridgeInputReceiver.InputCommand
                {
                    Type = BridgeInputReceiver.CommandType.KeyUp,
                    Key = _keyHoldKeyCode
                });
            }

            // Check if result is ready
            if (!BridgeInputReceiver.ResultReady) return;

            // For key commands, wait until key up result is also ready (if hold was used)
            if (_inputCommandType == "key" && _keyHoldPending) return;

            var result = BridgeInputReceiver.LatestResult;
            BridgeInputReceiver.ResultReady = false;

            string response;
            if (_inputCommandType == "click")
                response = FormatClickResponse(result);
            else
                response = FormatKeyResponse(result);

            _inputPending = false;
            _keyHoldPending = false;

            // Write response
            var sb = new StringBuilder();
            sb.AppendLine($"<!-- Request: {_inputCommandType} -->");
            sb.AppendLine($"<!-- Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss} -->");
            sb.AppendLine();
            sb.Append(response);

            File.WriteAllText(ResponseFile, sb.ToString(), Utf8Bom);
            UnsubscribeInputUpdate();
        }

        #endregion

        #region Response Formatting

        private static string FormatClickResponse(BridgeInputReceiver.InputResult result)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# Click at ({_inputX:F0}, {_inputY:F0})");
            sb.AppendLine();

            if (!string.IsNullOrEmpty(result.Error))
            {
                sb.AppendLine($"**Error:** {result.Error}");
                return sb.ToString();
            }

            // 3D hit
            if (result.Hit3D)
            {
                sb.AppendLine($"**3D Hit:** {result.Hit3DObjectPath}");
                sb.AppendLine($"  - Collider: {result.Hit3DComponentName}");
                sb.AppendLine($"  - Point: ({result.Hit3DPoint.x:F2}, {result.Hit3DPoint.y:F2}, {result.Hit3DPoint.z:F2})");
                sb.AppendLine($"  - Distance: {result.Hit3DDistance:F2}");
            }
            else
            {
                sb.AppendLine("**3D Hit:** none");
            }

            sb.AppendLine();

            // 2D hit
            if (result.Hit2D)
            {
                sb.AppendLine($"**2D Hit:** {result.Hit2DObjectPath}");
                sb.AppendLine($"  - Collider: {result.Hit2DComponentName}");
                sb.AppendLine($"  - Point: ({result.Hit2DPoint.x:F2}, {result.Hit2DPoint.y:F2})");
            }
            else
            {
                sb.AppendLine("**2D Hit:** none");
            }

            sb.AppendLine();

            // UI hit
            if (result.HitUI)
            {
                sb.AppendLine($"**UI Hit:** {result.HitUIPath}");
                if (!string.IsNullOrEmpty(result.HitUIText))
                    sb.AppendLine($"  - Text: \"{result.HitUIText}\"");
            }
            else
            {
                sb.AppendLine("**UI Hit:** none");
            }

            // Invoked callbacks
            if (result.InvokedCallbacks.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("**Invoked:**");
                foreach (var cb in result.InvokedCallbacks)
                    sb.AppendLine($"  - {cb}");
            }

            return sb.ToString();
        }

        private static string FormatKeyResponse(BridgeInputReceiver.InputResult result)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# Key: {_inputKeyName}");
            sb.AppendLine();

            if (!string.IsNullOrEmpty(result.Error))
            {
                sb.AppendLine($"**Error:** {result.Error}");
                return sb.ToString();
            }

            sb.AppendLine($"**KeyCode:** {result.KeyName}");
            sb.AppendLine($"**Status:** {(result.KeySent ? "sent" : "failed")}");

            if (result.InvokedCallbacks.Count > 0)
            {
                sb.AppendLine();
                foreach (var cb in result.InvokedCallbacks)
                    sb.AppendLine($"- {cb}");
            }

            return sb.ToString();
        }

        #endregion
    }
}
