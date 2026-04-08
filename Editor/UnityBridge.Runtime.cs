using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace Editor
{
    /// <summary>
    /// Runtime commands: inspect/set via reflection, spawn, destroy, camera, visible.
    /// All commands require Play Mode. Uses reflection instead of SerializedObject
    /// because SerializedProperty is an Editor-only API that doesn't work at runtime.
    /// </summary>
    public static partial class UnityBridge
    {
        #region Reflection Helpers

        // Fields to skip when enumerating component members via reflection
        private static readonly HashSet<string> ReflectionSkipFields = new()
        {
            "gameObject", "transform", "tag", "name", "hideFlags", "enabled",
            "isActiveAndEnabled", "useGUILayout", "runInEditMode",
            "destroyCancellationToken", "didStart", "didAwake"
        };

        // Types we know how to format nicely
        private static readonly HashSet<Type> SupportedValueTypes = new()
        {
            typeof(int), typeof(float), typeof(double), typeof(bool), typeof(string),
            typeof(Vector2), typeof(Vector3), typeof(Vector4), typeof(Quaternion),
            typeof(Color), typeof(Color32), typeof(Rect), typeof(Bounds),
            typeof(Vector2Int), typeof(Vector3Int), typeof(LayerMask)
        };

        /// <summary>
        /// Export a component's public fields and properties via reflection.
        /// Returns formatted markdown lines.
        /// </summary>
        private static void ExportComponentViaReflection(Component comp, StringBuilder sb, int indent, int maxFields = 8)
        {
            var prefix = new string(' ', indent * 2);
            var type = comp.GetType();
            var count = 0;

            // Public instance fields
            var fields = type.GetFields(BindingFlags.Public | BindingFlags.Instance);
            foreach (var field in fields)
            {
                if (count >= maxFields) break;
                if (ReflectionSkipFields.Contains(field.Name)) continue;
                if (field.IsSpecialName) continue;

                try
                {
                    var value = field.GetValue(comp);
                    var formatted = FormatReflectedValue(value, field.FieldType);
                    if (formatted != null)
                    {
                        sb.AppendLine($"{prefix}- {field.Name}: {formatted}");
                        count++;
                    }
                }
                catch { /* skip fields that throw */ }
            }

            // Public instance properties with getters (no indexers)
            var props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.GetIndexParameters().Length == 0);
            foreach (var prop in props)
            {
                if (count >= maxFields) break;
                if (ReflectionSkipFields.Contains(prop.Name)) continue;
                // Skip properties declared on base Unity types (Component, Behaviour, MonoBehaviour)
                if (prop.DeclaringType == typeof(Component) ||
                    prop.DeclaringType == typeof(Behaviour) ||
                    prop.DeclaringType == typeof(MonoBehaviour) ||
                    prop.DeclaringType == typeof(UnityEngine.Object))
                    continue;

                try
                {
                    var value = prop.GetValue(comp);
                    var formatted = FormatReflectedValue(value, prop.PropertyType);
                    if (formatted != null)
                    {
                        sb.AppendLine($"{prefix}- {prop.Name}: {formatted}");
                        count++;
                    }
                }
                catch { /* skip properties that throw */ }
            }
        }

        /// <summary>
        /// Format a reflected value to a human-readable string.
        /// Returns null for unsupported or null values.
        /// </summary>
        private static string FormatReflectedValue(object value, Type type)
        {
            if (value == null) return "null";

            // Primitive types
            if (type == typeof(int)) return value.ToString();
            if (type == typeof(float)) return ((float)value).ToString("F2");
            if (type == typeof(double)) return ((double)value).ToString("F2");
            if (type == typeof(bool)) return value.ToString().ToLower();
            if (type == typeof(string))
            {
                var s = (string)value;
                return string.IsNullOrEmpty(s) ? null : $"\"{s}\"";
            }

            // Unity types
            if (type == typeof(Vector2)) return ((Vector2)value).ToString("F2");
            if (type == typeof(Vector3)) return ((Vector3)value).ToString("F2");
            if (type == typeof(Vector4)) return ((Vector4)value).ToString("F2");
            if (type == typeof(Vector2Int)) return value.ToString();
            if (type == typeof(Vector3Int)) return value.ToString();
            if (type == typeof(Quaternion))
            {
                var q = (Quaternion)value;
                var euler = q.eulerAngles;
                return $"({euler.x:F1}, {euler.y:F1}, {euler.z:F1})";
            }
            if (type == typeof(Color))
            {
                return $"#{ColorUtility.ToHtmlStringRGBA((Color)value)}";
            }
            if (type == typeof(Color32))
            {
                return $"#{ColorUtility.ToHtmlStringRGBA((Color32)value)}";
            }
            if (type == typeof(Rect))
            {
                var r = (Rect)value;
                return $"({r.x:F1}, {r.y:F1}, {r.width:F1}, {r.height:F1})";
            }
            if (type == typeof(Bounds))
            {
                var b = (Bounds)value;
                return $"center={b.center:F2} size={b.size:F2}";
            }
            if (type == typeof(LayerMask))
            {
                return LayerMask.LayerToName((LayerMask)value);
            }

            // Enum
            if (type.IsEnum) return value.ToString();

            // Unity Object reference
            if (typeof(UnityEngine.Object).IsAssignableFrom(type))
            {
                var obj = (UnityEngine.Object)value;
                return obj != null ? $"-> {obj.name}" : "null";
            }

            // Arrays and lists of simple types
            if (type.IsArray && SupportedValueTypes.Contains(type.GetElementType()))
            {
                var arr = (Array)value;
                if (arr.Length == 0) return "[]";
                if (arr.Length > 8) return $"[{arr.Length} items]";
                return "[" + string.Join(", ", arr.Cast<object>()) + "]";
            }

            return null; // unsupported type
        }

        /// <summary>
        /// Convert a JToken to a target C# type for runtime property setting.
        /// </summary>
        private static object ConvertJTokenToType(JToken token, Type targetType)
        {
            if (targetType == typeof(int)) return token.Value<int>();
            if (targetType == typeof(float)) return token.Value<float>();
            if (targetType == typeof(double)) return token.Value<double>();
            if (targetType == typeof(bool)) return token.Value<bool>();
            if (targetType == typeof(string)) return token.Value<string>();

            if (targetType == typeof(Vector2))
            {
                var arr = token as JArray;
                if (arr == null || arr.Count < 2) throw new ArgumentException("Vector2 requires [x, y]");
                return new Vector2(arr[0].Value<float>(), arr[1].Value<float>());
            }
            if (targetType == typeof(Vector3))
            {
                var arr = token as JArray;
                if (arr == null || arr.Count < 3) throw new ArgumentException("Vector3 requires [x, y, z]");
                return new Vector3(arr[0].Value<float>(), arr[1].Value<float>(), arr[2].Value<float>());
            }
            if (targetType == typeof(Vector2Int))
            {
                var arr = token as JArray;
                if (arr == null || arr.Count < 2) throw new ArgumentException("Vector2Int requires [x, y]");
                return new Vector2Int(arr[0].Value<int>(), arr[1].Value<int>());
            }
            if (targetType == typeof(Vector3Int))
            {
                var arr = token as JArray;
                if (arr == null || arr.Count < 3) throw new ArgumentException("Vector3Int requires [x, y, z]");
                return new Vector3Int(arr[0].Value<int>(), arr[1].Value<int>(), arr[2].Value<int>());
            }
            if (targetType == typeof(Vector4))
            {
                var arr = token as JArray;
                if (arr == null || arr.Count < 4) throw new ArgumentException("Vector4 requires [x, y, z, w]");
                return new Vector4(arr[0].Value<float>(), arr[1].Value<float>(), arr[2].Value<float>(), arr[3].Value<float>());
            }
            if (targetType == typeof(Quaternion))
            {
                var arr = token as JArray;
                if (arr == null) throw new ArgumentException("Quaternion requires [x, y, z, w] or euler [x, y, z]");
                if (arr.Count == 3)
                    return Quaternion.Euler(arr[0].Value<float>(), arr[1].Value<float>(), arr[2].Value<float>());
                if (arr.Count == 4)
                    return new Quaternion(arr[0].Value<float>(), arr[1].Value<float>(), arr[2].Value<float>(), arr[3].Value<float>());
                throw new ArgumentException("Quaternion requires [x, y, z] euler or [x, y, z, w]");
            }
            if (targetType == typeof(Color))
            {
                if (token.Type == JTokenType.String)
                {
                    var hex = token.Value<string>();
                    if (ColorUtility.TryParseHtmlString(hex, out var color))
                        return color;
                    throw new ArgumentException($"Invalid color hex: {hex}");
                }
                var arr = token as JArray;
                if (arr == null || arr.Count < 3) throw new ArgumentException("Color requires [r, g, b] or [r, g, b, a] or \"#hex\"");
                float a = arr.Count >= 4 ? arr[3].Value<float>() : 1f;
                return new Color(arr[0].Value<float>(), arr[1].Value<float>(), arr[2].Value<float>(), a);
            }
            if (targetType == typeof(Color32))
            {
                if (token.Type == JTokenType.String)
                {
                    var hex = token.Value<string>();
                    if (ColorUtility.TryParseHtmlString(hex, out var color))
                        return (Color32)color;
                    throw new ArgumentException($"Invalid color hex: {hex}");
                }
                var arr = token as JArray;
                if (arr == null || arr.Count < 3) throw new ArgumentException("Color32 requires [r, g, b] or [r, g, b, a] or \"#hex\"");
                byte a32 = arr.Count >= 4 ? arr[3].Value<byte>() : (byte)255;
                return new Color32(arr[0].Value<byte>(), arr[1].Value<byte>(), arr[2].Value<byte>(), a32);
            }
            if (targetType == typeof(LayerMask))
            {
                if (token.Type == JTokenType.String)
                    return (LayerMask)LayerMask.NameToLayer(token.Value<string>());
                return (LayerMask)token.Value<int>();
            }
            if (targetType.IsEnum)
            {
                if (token.Type == JTokenType.String)
                    return Enum.Parse(targetType, token.Value<string>(), true);
                return Enum.ToObject(targetType, token.Value<int>());
            }

            throw new ArgumentException($"Unsupported type: {targetType.Name}");
        }

        /// <summary>
        /// Find a field or property on a type by name. Returns (FieldInfo, PropertyInfo) — exactly one will be non-null.
        /// </summary>
        private static (FieldInfo field, PropertyInfo prop) FindMember(Type type, string name)
        {
            var field = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (field != null) return (field, null);

            var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (prop != null) return (null, prop);

            return (null, null);
        }

        /// <summary>
        /// Set a single field/property on a component via reflection.
        /// Returns (oldFormatted, newFormatted) for confirmation.
        /// </summary>
        private static (string oldVal, string newVal) SetReflectedValue(Component comp, string memberName, JToken value)
        {
            var type = comp.GetType();
            var (field, prop) = FindMember(type, memberName);

            if (field != null)
            {
                var oldValue = field.GetValue(comp);
                var oldFormatted = FormatReflectedValue(oldValue, field.FieldType) ?? "?";
                var converted = ConvertJTokenToType(value, field.FieldType);
                field.SetValue(comp, converted);
                var newFormatted = FormatReflectedValue(converted, field.FieldType) ?? "?";
                return (oldFormatted, newFormatted);
            }

            if (prop != null)
            {
                if (!prop.CanWrite)
                    throw new InvalidOperationException($"Property `{memberName}` is read-only");
                var oldValue = prop.GetValue(comp);
                var oldFormatted = FormatReflectedValue(oldValue, prop.PropertyType) ?? "?";
                var converted = ConvertJTokenToType(value, prop.PropertyType);
                prop.SetValue(comp, converted);
                var newFormatted = FormatReflectedValue(converted, prop.PropertyType) ?? "?";
                return (oldFormatted, newFormatted);
            }

            throw new ArgumentException($"Member `{memberName}` not found on `{type.Name}`");
        }

        #endregion

        #region Runtime Command Handlers

        private static string HandleRuntimeInspect(BridgeRequest request)
        {
            if (!EditorApplication.isPlaying)
                return "Error: runtime-inspect requires Play Mode. Use `play` to enter, or use `inspect` for Editor mode.";

            var path = request.path;
            if (string.IsNullOrEmpty(path))
                return "Error: path required. Example: {\"type\": \"runtime-inspect\", \"path\": \"Player\"}";

            var go = FindGameObjectByPath(path);
            if (go == null)
                return $"Error: GameObject not found: `{path}`";

            var depth = request.depth > 0 ? request.depth : 1;
            var filterComponent = request.component;
            var sb = new StringBuilder();

            sb.AppendLine($"# {go.name} (runtime)");
            sb.AppendLine($"**Path:** `{GetFullPath(go)}`");
            sb.AppendLine();

            ExportRuntimeGameObject(go, sb, 0, depth, filterComponent);

            return sb.ToString();
        }

        private static void ExportRuntimeGameObject(GameObject go, StringBuilder sb, int currentDepth, int maxDepth, string filterComponent)
        {
            var prefix = new string(' ', currentDepth * 2);
            var activeMarker = go.activeSelf ? "" : " *(inactive)*";

            if (currentDepth > 0)
                sb.AppendLine($"{prefix}**{go.name}**{activeMarker}");

            var components = go.GetComponents<Component>()
                .Where(c => c != null)
                .ToArray();

            foreach (var comp in components)
            {
                var compName = comp.GetType().Name;

                // Filter by component name if specified
                if (!string.IsNullOrEmpty(filterComponent) &&
                    !compName.Equals(filterComponent, StringComparison.OrdinalIgnoreCase))
                    continue;

                var enabledMarker = "";
                if (comp is Behaviour behaviour && !behaviour.enabled)
                    enabledMarker = " *(disabled)*";

                sb.AppendLine($"{prefix}  - **{compName}**{enabledMarker}");
                ExportComponentViaReflection(comp, sb, currentDepth + 2);
            }

            // Recurse into children
            if (currentDepth < maxDepth)
            {
                foreach (Transform child in go.transform)
                {
                    ExportRuntimeGameObject(child.gameObject, sb, currentDepth + 1, maxDepth, filterComponent);
                }
            }
        }

        private static string HandleRuntimeSet(BridgeRequest request)
        {
            if (!EditorApplication.isPlaying)
                return "Error: runtime-set requires Play Mode. Use `play` to enter, or use `set` for Editor mode.";

            var path = request.path;
            if (string.IsNullOrEmpty(path))
                return "Error: path required.";

            var go = FindGameObjectByPath(path);
            if (go == null)
                return $"Error: GameObject not found: `{path}`";

            if (string.IsNullOrEmpty(request.component))
                return "Error: component required. Example: {\"type\": \"runtime-set\", \"path\": \"Player\", \"component\": \"Rigidbody2D\", \"property\": \"velocity\", \"value\": [5, 0]}";

            // Find the component
            var comp = go.GetComponents<Component>()
                .FirstOrDefault(c => c != null && c.GetType().Name.Equals(request.component, StringComparison.OrdinalIgnoreCase));

            if (comp == null)
                return $"Error: Component `{request.component}` not found on `{path}`";

            var sb = new StringBuilder();
            sb.AppendLine($"Set `{path}` {comp.GetType().Name} (runtime):");

            // Single property
            if (!string.IsNullOrEmpty(request.property) && request.value != null)
            {
                try
                {
                    var (oldVal, newVal) = SetReflectedValue(comp, request.property, request.value);
                    sb.AppendLine($"  - {request.property} = {newVal} (was: {oldVal})");
                }
                catch (Exception ex)
                {
                    return $"Error setting `{request.property}`: {ex.Message}";
                }
            }
            // Batch properties
            else if (request.properties != null && request.properties.Length > 0)
            {
                foreach (var kv in request.properties)
                {
                    try
                    {
                        var (oldVal, newVal) = SetReflectedValue(comp, kv.key, kv.value);
                        sb.AppendLine($"  - {kv.key} = {newVal} (was: {oldVal})");
                    }
                    catch (Exception ex)
                    {
                        sb.AppendLine($"  - {kv.key}: Error — {ex.Message}");
                    }
                }
            }
            else
            {
                return "Error: property/value or properties required.";
            }

            return sb.ToString();
        }

        private static string HandleSpawn(BridgeRequest request)
        {
            if (!EditorApplication.isPlaying)
                return "Error: spawn requires Play Mode.";

            GameObject spawned = null;

            // Instantiate from prefab
            if (!string.IsNullOrEmpty(request.prefab))
            {
                GameObject prefabAsset = null;

                // Try AssetDatabase path first (Assets/...)
                if (request.prefab.StartsWith("Assets/"))
                {
                    prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(request.prefab);
                }

                // Try Resources path
                if (prefabAsset == null)
                {
                    prefabAsset = Resources.Load<GameObject>(request.prefab);
                }

                if (prefabAsset == null)
                    return $"Error: Prefab not found: `{request.prefab}`\nTry an asset path (Assets/Prefabs/Enemy.prefab) or Resources path (Enemy).";

                spawned = UnityEngine.Object.Instantiate(prefabAsset);
            }
            // Create empty GameObject
            else if (!string.IsNullOrEmpty(request.path))
            {
                var lastSlash = request.path.LastIndexOf('/');
                var name = lastSlash >= 0 ? request.path[(lastSlash + 1)..] : request.path;
                spawned = new GameObject(name);
            }
            else
            {
                return "Error: prefab or path required. Examples:\n" +
                       "  {\"type\": \"spawn\", \"prefab\": \"Assets/Prefabs/Enemy.prefab\"}\n" +
                       "  {\"type\": \"spawn\", \"path\": \"NewObject\", \"components\": [\"SpriteRenderer\"]}";
            }

            // Set name from path if prefab was used
            if (!string.IsNullOrEmpty(request.path))
            {
                var lastSlash = request.path.LastIndexOf('/');
                var name = lastSlash >= 0 ? request.path[(lastSlash + 1)..] : request.path;
                spawned.name = name;

                // Set parent from path
                if (lastSlash > 0)
                {
                    var parentPath = request.path[..lastSlash];
                    var parentGo = FindGameObjectByPath(parentPath);
                    if (parentGo != null)
                        spawned.transform.SetParent(parentGo.transform, false);
                }
            }

            // Explicit parent
            if (!string.IsNullOrEmpty(request.parent))
            {
                var parentGo = FindGameObjectByPath(request.parent);
                if (parentGo != null)
                    spawned.transform.SetParent(parentGo.transform, false);
                else
                    return $"Warning: Parent `{request.parent}` not found. Spawned `{spawned.name}` at root.\n" +
                           $"**Path:** `{GetFullPath(spawned)}`";
            }

            // Add components
            if (request.components != null)
            {
                foreach (var compName in request.components)
                {
                    var compType = FindType(compName);
                    if (compType != null)
                        spawned.AddComponent(compType);
                    else
                        Debug.LogWarning($"[UnityBridge] spawn: component not found: {compName}");
                }
            }

            var sb = new StringBuilder();
            sb.AppendLine($"Spawned: `{GetFullPath(spawned)}`");
            var comps = spawned.GetComponents<Component>()
                .Where(c => c != null && c is not Transform)
                .Select(c => c.GetType().Name);
            var compList = string.Join(", ", comps);
            if (!string.IsNullOrEmpty(compList))
                sb.AppendLine($"Components: {compList}");
            sb.AppendLine($"Position: {spawned.transform.position.ToString("F2")}");
            return sb.ToString();
        }

        private static string HandleRuntimeDestroy(BridgeRequest request)
        {
            if (!EditorApplication.isPlaying)
                return "Error: runtime-destroy requires Play Mode.";

            var path = request.path;
            if (string.IsNullOrEmpty(path))
                return "Error: path required. Example: {\"type\": \"runtime-destroy\", \"path\": \"Enemy\"}";

            var go = FindGameObjectByPath(path);
            if (go == null)
                return $"Error: GameObject not found: `{path}`";

            var fullPath = GetFullPath(go);
            UnityEngine.Object.Destroy(go);
            return $"Destroyed: `{fullPath}` (deferred to end of frame)";
        }

        private static string HandleCamera(BridgeRequest request)
        {
            if (!EditorApplication.isPlaying)
                return "Error: camera requires Play Mode.";

            // Find camera
            Camera cam;
            if (!string.IsNullOrEmpty(request.path))
            {
                var go = FindGameObjectByPath(request.path);
                if (go == null)
                    return $"Error: GameObject not found: `{request.path}`";
                cam = go.GetComponent<Camera>();
                if (cam == null)
                    return $"Error: No Camera component on `{request.path}`";
            }
            else
            {
                cam = Camera.main;
                if (cam == null)
                    return "Error: No main camera found. Tag a camera as MainCamera or use `path` to specify.";
            }

            // Write mode: set properties
            if (request.properties != null && request.properties.Length > 0)
            {
                var sb = new StringBuilder();
                sb.AppendLine($"Camera `{GetFullPath(cam.gameObject)}`:");

                foreach (var kv in request.properties)
                {
                    try
                    {
                        SetCameraProperty(cam, kv.key, kv.value);
                        sb.AppendLine($"  - {kv.key}: set");
                    }
                    catch (Exception ex)
                    {
                        sb.AppendLine($"  - {kv.key}: Error — {ex.Message}");
                    }
                }

                return sb.ToString();
            }

            // Single property write
            if (!string.IsNullOrEmpty(request.property) && request.value != null)
            {
                try
                {
                    SetCameraProperty(cam, request.property, request.value);
                    return $"Camera `{GetFullPath(cam.gameObject)}`: {request.property} set";
                }
                catch (Exception ex)
                {
                    return $"Error setting camera `{request.property}`: {ex.Message}";
                }
            }

            // Read mode: return current state
            return FormatCameraState(cam);
        }

        private static void SetCameraProperty(Camera cam, string key, JToken value)
        {
            switch (key.ToLower())
            {
                case "position":
                    var pos = ConvertJTokenToType(value, typeof(Vector3));
                    cam.transform.position = (Vector3)pos;
                    break;
                case "rotation":
                    var rot = ConvertJTokenToType(value, typeof(Quaternion));
                    cam.transform.rotation = (Quaternion)rot;
                    break;
                case "orthographicsize":
                case "orthosize":
                case "size":
                    cam.orthographicSize = value.Value<float>();
                    break;
                case "fieldofview":
                case "fov":
                    cam.fieldOfView = value.Value<float>();
                    break;
                case "orthographic":
                    cam.orthographic = value.Value<bool>();
                    break;
                case "nearclipplane":
                case "near":
                    cam.nearClipPlane = value.Value<float>();
                    break;
                case "farclipplane":
                case "far":
                    cam.farClipPlane = value.Value<float>();
                    break;
                case "backgroundcolor":
                case "bgcolor":
                    cam.backgroundColor = (Color)ConvertJTokenToType(value, typeof(Color));
                    break;
                default:
                    // Fallback: try reflection on Camera component
                    SetReflectedValue(cam, key, value);
                    break;
            }
        }

        private static string FormatCameraState(Camera cam)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# Camera: {cam.gameObject.name}");
            sb.AppendLine($"**Path:** `{GetFullPath(cam.gameObject)}`");
            sb.AppendLine();
            sb.AppendLine($"- position: {cam.transform.position.ToString("F2")}");
            sb.AppendLine($"- rotation: ({cam.transform.eulerAngles.x:F1}, {cam.transform.eulerAngles.y:F1}, {cam.transform.eulerAngles.z:F1})");
            sb.AppendLine($"- projection: {(cam.orthographic ? "Orthographic" : "Perspective")}");
            if (cam.orthographic)
                sb.AppendLine($"- orthographicSize: {cam.orthographicSize:F2}");
            else
                sb.AppendLine($"- fieldOfView: {cam.fieldOfView:F1}");
            sb.AppendLine($"- nearClipPlane: {cam.nearClipPlane:F2}");
            sb.AppendLine($"- farClipPlane: {cam.farClipPlane:F1}");
            sb.AppendLine($"- viewport: {cam.rect}");
            sb.AppendLine($"- pixelWidth: {cam.pixelWidth}");
            sb.AppendLine($"- pixelHeight: {cam.pixelHeight}");
            sb.AppendLine($"- backgroundColor: #{ColorUtility.ToHtmlStringRGBA(cam.backgroundColor)}");
            return sb.ToString();
        }

        private static string HandleVisible(BridgeRequest request)
        {
            if (!EditorApplication.isPlaying)
                return "Error: visible requires Play Mode.";

            var cam = Camera.main;
            if (cam == null)
                return "Error: No main camera found.";

            var sb = new StringBuilder();
            sb.AppendLine($"# Visible Objects (Camera: {cam.gameObject.name})");
            sb.AppendLine($"Resolution: {cam.pixelWidth}x{cam.pixelHeight}");
            sb.AppendLine();
            sb.AppendLine("| Object | Path | Screen (x,y) | World (x,y,z) | Type |");
            sb.AppendLine("|--------|------|-------------|---------------|------|");

            var entries = new List<(string name, string path, Vector2 screen, Vector3 world, string type)>();

            // 3D/2D Renderers
            var renderers = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None);
            foreach (var r in renderers)
            {
                if (!r.isVisible) continue;
                if (r.gameObject.hideFlags.HasFlag(HideFlags.HideAndDontSave)) continue;

                var worldPos = r.bounds.center;
                var screenPos = cam.WorldToScreenPoint(worldPos);
                if (screenPos.z < 0) continue; // behind camera

                // Flip Y for agent (top-left origin)
                var agentY = cam.pixelHeight - screenPos.y;

                entries.Add((
                    r.gameObject.name,
                    GetFullPath(r.gameObject),
                    new Vector2(screenPos.x, agentY),
                    worldPos,
                    r.GetType().Name
                ));
            }

            // UI elements (Canvas)
            var graphics = UnityEngine.Object.FindObjectsByType<Graphic>(FindObjectsSortMode.None);
            foreach (var g in graphics)
            {
                if (!g.gameObject.activeInHierarchy) continue;
                if (!g.enabled) continue;
                if (g.gameObject.hideFlags.HasFlag(HideFlags.HideAndDontSave)) continue;

                var rectTransform = g.rectTransform;
                var corners = new Vector3[4];
                rectTransform.GetWorldCorners(corners);
                var center = (corners[0] + corners[2]) / 2f;

                // For screen-space overlay canvas, world corners are already in screen space
                var canvas = g.canvas;
                Vector2 screenCenter;
                if (canvas != null && canvas.renderMode == RenderMode.ScreenSpaceOverlay)
                {
                    screenCenter = new Vector2(center.x, cam.pixelHeight - center.y);
                }
                else
                {
                    var sp = cam.WorldToScreenPoint(center);
                    if (sp.z < 0) continue;
                    screenCenter = new Vector2(sp.x, cam.pixelHeight - sp.y);
                }

                entries.Add((
                    g.gameObject.name,
                    GetFullPath(g.gameObject),
                    screenCenter,
                    center,
                    g.GetType().Name
                ));
            }

            // Sort by screen Y (top to bottom), then X
            entries.Sort((a, b) =>
            {
                var cmp = a.screen.y.CompareTo(b.screen.y);
                return cmp != 0 ? cmp : a.screen.x.CompareTo(b.screen.x);
            });

            foreach (var e in entries)
            {
                var screenStr = $"({e.screen.x:F0}, {e.screen.y:F0})";
                var worldStr = e.type.Contains("Image") || e.type.Contains("Text")
                    ? "--"
                    : $"({e.world.x:F1}, {e.world.y:F1}, {e.world.z:F1})";
                sb.AppendLine($"| {e.name} | {e.path} | {screenStr} | {worldStr} | {e.type} |");
            }

            if (entries.Count == 0)
                sb.AppendLine("| *(none)* | | | | |");

            sb.AppendLine();
            sb.AppendLine($"Total: {entries.Count} objects");

            return sb.ToString();
        }

        #endregion
    }
}
