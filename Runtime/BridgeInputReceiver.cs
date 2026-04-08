using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;

namespace UnityBridge
{
    /// <summary>
    /// Runtime MonoBehaviour injected into Play Mode scene by UnityBridge.Input.cs.
    /// Processes queued input commands (clicks, keys) from the Editor side.
    ///
    /// Communication uses static fields — Editor and Runtime share the same process,
    /// so no serialization is needed. The Editor enqueues commands, this component
    /// dequeues and executes them in Update(), then writes results back.
    ///
    /// Hidden from the scene hierarchy via HideFlags.HideAndDontSave.
    /// </summary>
    public class BridgeInputReceiver : MonoBehaviour
    {
        #region Static Communication Channel

        public enum CommandType { Click, KeyDown, KeyUp }

        public struct InputCommand
        {
            public CommandType Type;
            public float X;         // screen X (Unity coords, bottom-left origin)
            public float Y;         // screen Y (Unity coords, bottom-left origin)
            public int Button;      // mouse button: 0=left, 1=right, 2=middle
            public KeyCode Key;
        }

        public class InputResult
        {
            // 3D raycast hit
            public bool Hit3D;
            public string Hit3DObjectPath;
            public string Hit3DComponentName;
            public Vector3 Hit3DPoint;
            public float Hit3DDistance;

            // 2D raycast hit
            public bool Hit2D;
            public string Hit2DObjectPath;
            public string Hit2DComponentName;
            public Vector2 Hit2DPoint;

            // UI hit
            public bool HitUI;
            public string HitUIPath;
            public string HitUIText;

            // Key result
            public string KeyName;
            public bool KeySent;

            // Invocation results
            public List<string> InvokedCallbacks = new();
            public string Error;
        }

        /// <summary>Queue of input commands to process. Written by Editor, read by Runtime.</summary>
        public static readonly Queue<InputCommand> PendingCommands = new();

        /// <summary>Result of the last processed command. Written by Runtime, read by Editor.</summary>
        public static InputResult LatestResult;

        /// <summary>True when a result is ready for the Editor to read.</summary>
        public static bool ResultReady;

        /// <summary>Singleton guard.</summary>
        private static BridgeInputReceiver _instance;

        #endregion

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }
            _instance = this;
            DontDestroyOnLoad(gameObject);
        }

        private void OnDestroy()
        {
            if (_instance == this)
                _instance = null;
        }

        private void Update()
        {
            if (PendingCommands.Count == 0) return;

            var cmd = PendingCommands.Dequeue();

            switch (cmd.Type)
            {
                case CommandType.Click:
                    ProcessClick(cmd);
                    break;
                case CommandType.KeyDown:
                    ProcessKeyDown(cmd);
                    break;
                case CommandType.KeyUp:
                    ProcessKeyUp(cmd);
                    break;
            }
        }

        #region Click Processing

        private void ProcessClick(InputCommand cmd)
        {
            var result = new InputResult();
            var screenPoint = new Vector3(cmd.X, cmd.Y, 0);
            var cam = Camera.main;

            if (cam == null)
            {
                result.Error = "No main camera found";
                LatestResult = result;
                ResultReady = true;
                return;
            }

            // 3D Physics Raycast
            var ray = cam.ScreenPointToRay(screenPoint);
            if (Physics.Raycast(ray, out var hit3D))
            {
                result.Hit3D = true;
                result.Hit3DObjectPath = GetPath(hit3D.collider.gameObject);
                result.Hit3DComponentName = hit3D.collider.GetType().Name;
                result.Hit3DPoint = hit3D.point;
                result.Hit3DDistance = hit3D.distance;

                // Invoke click handlers
                InvokeClickHandlers(hit3D.collider.gameObject, cmd.Button, result);
            }

            // 2D Physics Raycast
            var worldPoint2D = (Vector2)cam.ScreenToWorldPoint(new Vector3(cmd.X, cmd.Y, cam.nearClipPlane));
            var hit2D = Physics2D.OverlapPoint(worldPoint2D);
            if (hit2D != null)
            {
                result.Hit2D = true;
                result.Hit2DObjectPath = GetPath(hit2D.gameObject);
                result.Hit2DComponentName = hit2D.GetType().Name;
                result.Hit2DPoint = worldPoint2D;

                // Invoke click handlers (only if different from 3D hit)
                if (!result.Hit3D || result.Hit3DObjectPath != result.Hit2DObjectPath)
                    InvokeClickHandlers(hit2D.gameObject, cmd.Button, result);
            }

            // UI Raycast via EventSystem
            if (EventSystem.current != null)
            {
                var pointerData = new PointerEventData(EventSystem.current)
                {
                    position = new Vector2(cmd.X, cmd.Y),
                    button = cmd.Button == 0 ? PointerEventData.InputButton.Left :
                             cmd.Button == 1 ? PointerEventData.InputButton.Right :
                             PointerEventData.InputButton.Middle
                };

                var raycastResults = new List<RaycastResult>();
                EventSystem.current.RaycastAll(pointerData, raycastResults);

                if (raycastResults.Count > 0)
                {
                    var uiHit = raycastResults[0];
                    result.HitUI = true;
                    result.HitUIPath = GetPath(uiHit.gameObject);

                    // Try to get text content
                    var tmpText = uiHit.gameObject.GetComponent<TMPro.TMP_Text>();
                    if (tmpText != null)
                        result.HitUIText = tmpText.text;
                    else
                    {
                        var uiText = uiHit.gameObject.GetComponent<UnityEngine.UI.Text>();
                        if (uiText != null)
                            result.HitUIText = uiText.text;
                    }

                    // Execute pointer click on UI element
                    ExecuteEvents.Execute(uiHit.gameObject, pointerData, ExecuteEvents.pointerClickHandler);
                    result.InvokedCallbacks.Add($"PointerClick on {uiHit.gameObject.name}");
                }
            }

            LatestResult = result;
            ResultReady = true;
        }

        private void InvokeClickHandlers(GameObject target, int button, InputResult result)
        {
            if (button == 0)
            {
                target.SendMessage("OnMouseDown", SendMessageOptions.DontRequireReceiver);
                result.InvokedCallbacks.Add($"OnMouseDown on {target.name}");
            }

            // Also try pointer click via ExecuteEvents (works for objects with IPointerClickHandler)
            var eventSystem = EventSystem.current;
            if (eventSystem == null) return;

            var pointerData = new PointerEventData(eventSystem)
            {
                button = button == 0 ? PointerEventData.InputButton.Left :
                         button == 1 ? PointerEventData.InputButton.Right :
                         PointerEventData.InputButton.Middle
            };

            if (ExecuteEvents.Execute(target, pointerData, ExecuteEvents.pointerClickHandler))
                result.InvokedCallbacks.Add($"IPointerClick on {target.name}");
        }

        #endregion

        #region Key Processing

        private void ProcessKeyDown(InputCommand cmd)
        {
            var result = new InputResult
            {
                KeyName = cmd.Key.ToString(),
                KeySent = true
            };

#if ENABLE_INPUT_SYSTEM
            try
            {
                InjectKeyNewInputSystem(cmd.Key, true);
                result.InvokedCallbacks.Add($"InputSystem: {cmd.Key} down");
            }
            catch (System.Exception ex)
            {
                result.Error = $"InputSystem injection failed: {ex.Message}";
            }
#else
            result.InvokedCallbacks.Add($"Key {cmd.Key} queued (legacy Input — no injection available)");
#endif

            LatestResult = result;
            ResultReady = true;
        }

        private void ProcessKeyUp(InputCommand cmd)
        {
            var result = new InputResult
            {
                KeyName = cmd.Key.ToString(),
                KeySent = true
            };

#if ENABLE_INPUT_SYSTEM
            try
            {
                InjectKeyNewInputSystem(cmd.Key, false);
                result.InvokedCallbacks.Add($"InputSystem: {cmd.Key} up");
            }
            catch (System.Exception ex)
            {
                result.Error = $"InputSystem injection failed: {ex.Message}";
            }
#else
            result.InvokedCallbacks.Add($"Key {cmd.Key} released (legacy Input — no injection available)");
#endif

            LatestResult = result;
            ResultReady = true;
        }

#if ENABLE_INPUT_SYSTEM
        private static void InjectKeyNewInputSystem(KeyCode keyCode, bool pressed)
        {
            var keyboard = UnityEngine.InputSystem.Keyboard.current;
            if (keyboard == null) return;

            var key = KeyCodeToInputSystemKey(keyCode);
            if (key == UnityEngine.InputSystem.Key.None) return;

            using (UnityEngine.InputSystem.LowLevel.StateEvent.From(keyboard, out var eventPtr))
            {
                keyboard[key].WriteValueIntoEvent(pressed ? 1f : 0f, eventPtr);
                UnityEngine.InputSystem.InputSystem.QueueEvent(eventPtr);
            }
        }

        private static UnityEngine.InputSystem.Key KeyCodeToInputSystemKey(KeyCode keyCode)
        {
            // Map common KeyCodes to InputSystem Key enum
            return keyCode switch
            {
                KeyCode.A => UnityEngine.InputSystem.Key.A,
                KeyCode.B => UnityEngine.InputSystem.Key.B,
                KeyCode.C => UnityEngine.InputSystem.Key.C,
                KeyCode.D => UnityEngine.InputSystem.Key.D,
                KeyCode.E => UnityEngine.InputSystem.Key.E,
                KeyCode.F => UnityEngine.InputSystem.Key.F,
                KeyCode.G => UnityEngine.InputSystem.Key.G,
                KeyCode.H => UnityEngine.InputSystem.Key.H,
                KeyCode.I => UnityEngine.InputSystem.Key.I,
                KeyCode.J => UnityEngine.InputSystem.Key.J,
                KeyCode.K => UnityEngine.InputSystem.Key.K,
                KeyCode.L => UnityEngine.InputSystem.Key.L,
                KeyCode.M => UnityEngine.InputSystem.Key.M,
                KeyCode.N => UnityEngine.InputSystem.Key.N,
                KeyCode.O => UnityEngine.InputSystem.Key.O,
                KeyCode.P => UnityEngine.InputSystem.Key.P,
                KeyCode.Q => UnityEngine.InputSystem.Key.Q,
                KeyCode.R => UnityEngine.InputSystem.Key.R,
                KeyCode.S => UnityEngine.InputSystem.Key.S,
                KeyCode.T => UnityEngine.InputSystem.Key.T,
                KeyCode.U => UnityEngine.InputSystem.Key.U,
                KeyCode.V => UnityEngine.InputSystem.Key.V,
                KeyCode.W => UnityEngine.InputSystem.Key.W,
                KeyCode.X => UnityEngine.InputSystem.Key.X,
                KeyCode.Y => UnityEngine.InputSystem.Key.Y,
                KeyCode.Z => UnityEngine.InputSystem.Key.Z,
                KeyCode.Alpha0 => UnityEngine.InputSystem.Key.Digit0,
                KeyCode.Alpha1 => UnityEngine.InputSystem.Key.Digit1,
                KeyCode.Alpha2 => UnityEngine.InputSystem.Key.Digit2,
                KeyCode.Alpha3 => UnityEngine.InputSystem.Key.Digit3,
                KeyCode.Alpha4 => UnityEngine.InputSystem.Key.Digit4,
                KeyCode.Alpha5 => UnityEngine.InputSystem.Key.Digit5,
                KeyCode.Alpha6 => UnityEngine.InputSystem.Key.Digit6,
                KeyCode.Alpha7 => UnityEngine.InputSystem.Key.Digit7,
                KeyCode.Alpha8 => UnityEngine.InputSystem.Key.Digit8,
                KeyCode.Alpha9 => UnityEngine.InputSystem.Key.Digit9,
                KeyCode.Space => UnityEngine.InputSystem.Key.Space,
                KeyCode.Return => UnityEngine.InputSystem.Key.Enter,
                KeyCode.Escape => UnityEngine.InputSystem.Key.Escape,
                KeyCode.Tab => UnityEngine.InputSystem.Key.Tab,
                KeyCode.Backspace => UnityEngine.InputSystem.Key.Backspace,
                KeyCode.Delete => UnityEngine.InputSystem.Key.Delete,
                KeyCode.LeftShift => UnityEngine.InputSystem.Key.LeftShift,
                KeyCode.RightShift => UnityEngine.InputSystem.Key.RightShift,
                KeyCode.LeftControl => UnityEngine.InputSystem.Key.LeftCtrl,
                KeyCode.RightControl => UnityEngine.InputSystem.Key.RightCtrl,
                KeyCode.LeftAlt => UnityEngine.InputSystem.Key.LeftAlt,
                KeyCode.RightAlt => UnityEngine.InputSystem.Key.RightAlt,
                KeyCode.UpArrow => UnityEngine.InputSystem.Key.UpArrow,
                KeyCode.DownArrow => UnityEngine.InputSystem.Key.DownArrow,
                KeyCode.LeftArrow => UnityEngine.InputSystem.Key.LeftArrow,
                KeyCode.RightArrow => UnityEngine.InputSystem.Key.RightArrow,
                KeyCode.F1 => UnityEngine.InputSystem.Key.F1,
                KeyCode.F2 => UnityEngine.InputSystem.Key.F2,
                KeyCode.F3 => UnityEngine.InputSystem.Key.F3,
                KeyCode.F4 => UnityEngine.InputSystem.Key.F4,
                KeyCode.F5 => UnityEngine.InputSystem.Key.F5,
                KeyCode.F6 => UnityEngine.InputSystem.Key.F6,
                KeyCode.F7 => UnityEngine.InputSystem.Key.F7,
                KeyCode.F8 => UnityEngine.InputSystem.Key.F8,
                KeyCode.F9 => UnityEngine.InputSystem.Key.F9,
                KeyCode.F10 => UnityEngine.InputSystem.Key.F10,
                KeyCode.F11 => UnityEngine.InputSystem.Key.F11,
                KeyCode.F12 => UnityEngine.InputSystem.Key.F12,
                _ => UnityEngine.InputSystem.Key.None
            };
        }
#endif

        #endregion

        #region Helpers

        private static string GetPath(GameObject go)
        {
            var path = go.name;
            var parent = go.transform.parent;
            while (parent != null)
            {
                path = parent.name + "/" + path;
                parent = parent.parent;
            }
            return path;
        }

        #endregion
    }
}
