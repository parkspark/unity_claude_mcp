// MCP bridge for the Unity Editor.
// Listens on a local TCP port (default 8722, override with UNITY_MCP_PORT env var),
// receives one JSON command per connection (newline-terminated) and executes it on
// the editor main thread, then writes back one JSON line and closes the connection.
//
// Protocol:  request  = {"command": "...", "params": {...}}\n
//            response = {"status": "ok", "result": {...}}\n
//                     | {"status": "error", "error": "..."}\n

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using UnityEditor.Compilation;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace McpBridge
{
    [InitializeOnLoad]
    public static class UnityMcpBridge
    {
        const string BridgeVersion = "0.2.1";
        const int DefaultPort = 8722;

        static TcpListener listener;
        static volatile bool running;
        static int port = DefaultPort;
        static double nextBindRetryAt;
        static int bindRetriesLeft;

        class Request
        {
            public JObject payload;
            public TcpClient client;
        }

        static readonly ConcurrentQueue<Request> pending = new ConcurrentQueue<Request>();

        // Every accepted client socket, until its response is written. A client socket
        // orphaned by a domain reload stays CLOSE_WAIT and keeps the local address
        // occupied, which blocks rebinding the port — so StopListener closes them all.
        static readonly HashSet<TcpClient> activeClients = new HashSet<TcpClient>();
        static readonly object clientsLock = new object();

        static void TrackClient(TcpClient client)
        {
            lock (clientsLock) activeClients.Add(client);
        }

        static void CloseClient(TcpClient client)
        {
            lock (clientsLock) activeClients.Remove(client);
            try { client.Close(); } catch { }
        }

        static readonly object logLock = new object();
        static readonly List<JObject> logBuffer = new List<JObject>();
        const int MaxLogEntries = 500;

        static UnityMcpBridge()
        {
            // Parallel asset import worker processes also run [InitializeOnLoad] editor
            // code. They must never bind the bridge port, or they can steal it from the
            // main editor while its domain reload has the port briefly released.
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            Application.logMessageReceivedThreaded -= OnLogMessage;
            Application.logMessageReceivedThreaded += OnLogMessage;
            CompilationPipeline.compilationStarted -= OnCompilationStarted;
            CompilationPipeline.compilationStarted += OnCompilationStarted;
            EditorApplication.update -= ProcessQueue;
            EditorApplication.update += ProcessQueue;
            AssemblyReloadEvents.beforeAssemblyReload -= StopListener;
            AssemblyReloadEvents.beforeAssemblyReload += StopListener;
            EditorApplication.quitting -= StopListener;
            EditorApplication.quitting += StopListener;
            // beforeAssemblyReload does not fire for every teardown (notably the
            // project-open reload). DomainUnload always does — without this, the
            // listening socket leaks into the next domain and blocks the rebind.
            AppDomain.CurrentDomain.DomainUnload += OnDomainUnload;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            // Never bind directly from the constructor: the project-open boot domain is
            // torn down without firing beforeAssemblyReload/DomainUnload, so a socket
            // bound here would squat the port for the entire process lifetime.
            // delayCall only fires in a domain that survives to its first editor tick.
            EditorApplication.delayCall += StartListener;
        }

        [MenuItem("Tools/MCP Bridge/Restart Listener")]
        static void RestartMenuItem()
        {
            StopListener();
            StartListener();
        }

        [MenuItem("Tools/MCP Bridge/Status")]
        static void StatusMenuItem()
        {
            Debug.Log($"[McpBridge] running={running} port={port} pending={pending.Count}");
        }

        static void StartListener()
        {
            if (TryStartListener(silent: false)) return;
            // The port can be held briefly across a domain reload (previous domain's
            // socket still closing, or another process letting go). Keep retrying from
            // the update loop instead of giving up.
            bindRetriesLeft = 30;
            nextBindRetryAt = EditorApplication.timeSinceStartup + 2.0;
        }

        static bool TryStartListener(bool silent)
        {
            if (running) return true;
            var env = Environment.GetEnvironmentVariable("UNITY_MCP_PORT");
            int basePort = DefaultPort;
            if (!string.IsNullOrEmpty(env) && int.TryParse(env, out var p)) basePort = p;
            // A socket orphaned by a domain reload can squat a port for the whole editor
            // process lifetime, so walk a small range instead of fighting for one port.
            // The actual bound port is published in Library/McpBridgePort.txt.
            Exception last = null;
            for (int i = 0; i < 20; i++)
            {
                int candidate = basePort + i;
                try
                {
                    listener = new TcpListener(IPAddress.Loopback, candidate);
                    listener.Start();
                    running = true;
                    port = candidate;
                    WritePortFile(candidate);
                    Debug.Log($"[McpBridge] Listening on 127.0.0.1:{candidate}");
                    return true;
                }
                catch (Exception e)
                {
                    last = e;
                }
            }
            running = false;
            if (!silent)
                Debug.LogError($"[McpBridge] Failed to start listener on ports {basePort}-{basePort + 19}: {last?.Message}. Retrying for up to 60s...");
            return false;
        }

        static void WritePortFile(int boundPort)
        {
            try
            {
                File.WriteAllText(
                    Path.Combine(Directory.GetCurrentDirectory(), "Library", "McpBridgePort.txt"),
                    boundPort.ToString());
            }
            catch { }
        }

        static void TryBindRetry()
        {
            if (running || bindRetriesLeft <= 0) return;
            if (EditorApplication.timeSinceStartup < nextBindRetryAt) return;
            nextBindRetryAt = EditorApplication.timeSinceStartup + 2.0;
            bindRetriesLeft--;
            if (TryStartListener(silent: true))
            {
                bindRetriesLeft = 0;
                return;
            }
            if (bindRetriesLeft == 0)
                Debug.LogError($"[McpBridge] Could not bind port {port} after retries. Use Tools/MCP Bridge/Restart Listener.");
        }

        static void OnDomainUnload(object sender, EventArgs e) => StopListener();

        static void StopListener()
        {
            running = false;
            try { listener?.Stop(); } catch { }
            listener = null;
            // Close every in-flight client socket so nothing keeps the local address
            // occupied across a domain reload, and drop their queued requests.
            lock (clientsLock)
            {
                foreach (var c in activeClients)
                    try { c.Close(); } catch { }
                activeClients.Clear();
            }
            while (pending.TryDequeue(out _)) { }
        }

        // Accepting happens on the editor main thread via non-blocking Pending() polling
        // (see ProcessQueue). A dedicated accept thread would block in native accept(),
        // survive domain reloads, and strand the listening socket as an unkillable zombie.
        static void AcceptPending()
        {
            if (!running || listener == null) return;
            try
            {
                while (listener.Pending())
                {
                    var client = listener.AcceptTcpClient();
                    TrackClient(client);
                    ThreadPool.QueueUserWorkItem(_ => ReadRequest(client));
                }
            }
            catch { /* listener stopped mid-poll */ }
        }

        static void ReadRequest(TcpClient client)
        {
            try
            {
                client.ReceiveTimeout = 15000;
                var reader = new StreamReader(client.GetStream(), new UTF8Encoding(false));
                string line = reader.ReadLine();
                if (string.IsNullOrEmpty(line))
                {
                    CloseClient(client);
                    return;
                }
                JObject payload;
                try { payload = JObject.Parse(line); }
                catch (Exception e)
                {
                    WriteResponse(client, Err("invalid JSON request: " + e.Message));
                    return;
                }
                pending.Enqueue(new Request { payload = payload, client = client });
            }
            catch
            {
                CloseClient(client);
            }
        }

        static void ProcessQueue()
        {
            TryBindRetry();
            AcceptPending();
            ProcessPendingReleases();
            while (pending.TryDequeue(out var req))
            {
                JObject resp;
                try { resp = Execute(req.payload); }
                catch (Exception e) { resp = Err($"{e.GetType().Name}: {e.Message}"); }
                WriteResponse(req.client, resp);
            }
        }

        static void WriteResponse(TcpClient client, JObject resp)
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(resp.ToString(Formatting.None) + "\n");
                client.GetStream().Write(bytes, 0, bytes.Length);
            }
            catch { }
            finally
            {
                CloseClient(client);
            }
        }

        // 새 컴파일이 시작되면 이전 컴파일의 로그를 비운다. 컴파일이 '성공'하면 도메인 리로드가
        // 버퍼를 초기화하지만, '실패'하면 리로드가 없어 삭제·수정된 파일의 옛 에러가 영구히 남아
        // read_console가 stale 결과를 반환한다. 그래서 시작 시점에 직접 비운다 (Unity 콘솔의
        // "Clear on Recompile"과 동일한 동작).
        static void OnCompilationStarted(object context)
        {
            lock (logLock) logBuffer.Clear();
        }

        static void OnLogMessage(string condition, string stackTrace, LogType type)
        {
            var entry = new JObject
            {
                ["time"] = DateTime.Now.ToString("HH:mm:ss"),
                ["type"] = type.ToString(),
                ["message"] = condition,
            };
            if (type == LogType.Error || type == LogType.Exception)
                entry["stackTrace"] = stackTrace;
            lock (logLock)
            {
                logBuffer.Add(entry);
                if (logBuffer.Count > MaxLogEntries)
                    logBuffer.RemoveRange(0, logBuffer.Count - MaxLogEntries);
            }
        }

        // ---------------------------------------------------------------- dispatch

        static JObject Execute(JObject payload)
        {
            string cmd = (string)payload["command"];
            var p = payload["params"] as JObject ?? new JObject();
            switch (cmd)
            {
                case "ping": return CmdPing();
                case "get_state": return CmdGetState();
                case "get_hierarchy": return CmdGetHierarchy(p);
                case "get_gameobject": return CmdGetGameObject(p);
                case "create_gameobject": return CmdCreateGameObject(p);
                case "create_gameobjects": return CmdCreateGameObjects(p);
                case "modify_gameobject": return CmdModifyGameObject(p);
                case "delete_gameobject": return CmdDeleteGameObject(p);
                case "add_component": return CmdAddComponent(p);
                case "remove_component": return CmdRemoveComponent(p);
                case "set_component_property": return CmdSetComponentProperty(p);
                case "create_material": return CmdCreateMaterial(p);
                case "play": EditorApplication.isPlaying = true; return Ok(new JObject { ["isPlaying"] = true });
                case "pause": EditorApplication.isPaused = (bool?)p["paused"] ?? true; return Ok(new JObject { ["isPaused"] = EditorApplication.isPaused });
                case "stop": EditorApplication.isPlaying = false; return Ok(new JObject { ["isPlaying"] = false });
                case "execute_menu_item": return CmdExecuteMenuItem(p);
                case "read_console": return CmdReadConsole(p);
                case "create_scene": return CmdCreateScene(p);
                case "open_scene": return CmdOpenScene(p);
                case "save_scene": return CmdSaveScene();
                case "list_assets": return CmdListAssets(p);
                case "refresh_assets": AssetDatabase.Refresh(); return Ok(new JObject { ["refreshed"] = true });
                case "screenshot": return CmdScreenshot(p);
                case "send_key": return CmdSendKey(p);
                case "get_input_state": return CmdGetInputState();
                default: return Err($"unknown command: {cmd}");
            }
        }

        static JObject Ok(JToken result) => new JObject { ["status"] = "ok", ["result"] = result ?? new JObject() };
        static JObject Err(string message) => new JObject { ["status"] = "error", ["error"] = message };

        // ---------------------------------------------------------------- commands

        static JObject CmdPing()
        {
            return Ok(new JObject
            {
                ["bridgeVersion"] = BridgeVersion,
                ["unityVersion"] = Application.unityVersion,
                ["productName"] = Application.productName,
                ["projectPath"] = Path.GetDirectoryName(Application.dataPath),
                ["port"] = port,
            });
        }

        static JObject CmdGetState()
        {
            var scene = SceneManager.GetActiveScene();
            return Ok(new JObject
            {
                ["isPlaying"] = EditorApplication.isPlaying,
                ["isPaused"] = EditorApplication.isPaused,
                ["isCompiling"] = EditorApplication.isCompiling,
                ["isUpdating"] = EditorApplication.isUpdating,
                ["activeScene"] = new JObject
                {
                    ["name"] = scene.name,
                    ["path"] = scene.path,
                    ["isDirty"] = scene.isDirty,
                    ["rootCount"] = scene.rootCount,
                },
                ["selection"] = Selection.activeGameObject != null ? GetPath(Selection.activeGameObject.transform) : null,
            });
        }

        static JObject CmdGetHierarchy(JObject p)
        {
            int maxDepth = (int?)p["max_depth"] ?? 32;
            var scenes = new JArray();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                var roots = new JArray();
                foreach (var root in scene.GetRootGameObjects())
                    roots.Add(BuildNode(root.transform, maxDepth));
                scenes.Add(new JObject { ["name"] = scene.name, ["path"] = scene.path, ["rootObjects"] = roots });
            }
            return Ok(new JObject { ["scenes"] = scenes });
        }

        static JObject BuildNode(Transform t, int depth)
        {
            var comps = new JArray();
            foreach (var c in t.GetComponents<Component>())
                comps.Add(c == null ? "(missing)" : c.GetType().Name);
            var node = new JObject
            {
                ["name"] = t.name,
                ["active"] = t.gameObject.activeSelf,
                ["components"] = comps,
            };
            if (depth > 1 && t.childCount > 0)
            {
                var children = new JArray();
                foreach (Transform child in t)
                    children.Add(BuildNode(child, depth - 1));
                node["children"] = children;
            }
            return node;
        }

        static JObject CmdGetGameObject(JObject p)
        {
            var go = FindGameObject((string)p["target"]);
            if (go == null) return Err($"GameObject not found: {(string)p["target"]}");
            var comps = new JArray();
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null) { comps.Add(new JObject { ["type"] = "(missing)" }); continue; }
                var cj = new JObject { ["type"] = c.GetType().FullName };
                if (!(c is Transform))
                {
                    try { cj["data"] = JObject.Parse(JsonUtility.ToJson(c)); } catch { }
                }
                comps.Add(cj);
            }
            var tr = go.transform;
            return Ok(new JObject
            {
                ["name"] = go.name,
                ["path"] = GetPath(tr),
                ["activeSelf"] = go.activeSelf,
                ["activeInHierarchy"] = go.activeInHierarchy,
                ["tag"] = go.tag,
                ["layer"] = LayerMask.LayerToName(go.layer),
                ["transform"] = new JObject
                {
                    ["position"] = Vec3ToJArray(tr.position),
                    ["localPosition"] = Vec3ToJArray(tr.localPosition),
                    ["eulerAngles"] = Vec3ToJArray(tr.eulerAngles),
                    ["localScale"] = Vec3ToJArray(tr.localScale),
                },
                ["components"] = comps,
            });
        }

        // create_gameobject / create_gameobjects 공용. 실패 시 null을 반환하고
        // error를 채우며, 만들다 만 GameObject를 남기지 않는다.
        static GameObject CreateOne(JObject spec, out string error)
        {
            error = null;
            string name = (string)spec["name"] ?? "GameObject";
            string primitive = (string)spec["primitive"];
            GameObject go;
            if (!string.IsNullOrEmpty(primitive))
            {
                if (!Enum.TryParse<PrimitiveType>(primitive, true, out var pt))
                {
                    error = $"unknown primitive '{primitive}' (use Cube, Sphere, Capsule, Cylinder, Plane, Quad)";
                    return null;
                }
                go = GameObject.CreatePrimitive(pt);
            }
            else
            {
                go = new GameObject();
            }
            go.name = name;

            string parentPath = (string)spec["parent"];
            if (!string.IsNullOrEmpty(parentPath))
            {
                var parent = FindGameObject(parentPath);
                if (parent == null)
                {
                    UnityEngine.Object.DestroyImmediate(go);
                    error = $"parent not found: {parentPath}";
                    return null;
                }
                go.transform.SetParent(parent.transform, false);
            }

            ApplyTransform(go.transform, spec);
            Undo.RegisterCreatedObjectUndo(go, "MCP Create GameObject");
            return go;
        }

        static JObject CmdCreateGameObject(JObject p)
        {
            if (EditorApplication.isPlaying) return Err("cannot create GameObjects while in play mode");
            var go = CreateOne(p, out var error);
            if (go == null) return Err(error);
            Selection.activeGameObject = go;
            EditorSceneManager.MarkSceneDirty(go.scene);
            return Ok(new JObject { ["path"] = GetPath(go.transform) });
        }

        const int MaxBatchCreate = 500;
        const int MaxBatchReport = 20; // 응답에 나열할 경로/에러 수 (토큰 절약)

        static JObject CmdCreateGameObjects(JObject p)
        {
            if (EditorApplication.isPlaying) return Err("cannot create GameObjects while in play mode");
            if (!(p["objects"] is JArray specs) || specs.Count == 0)
                return Err("objects must be a non-empty array of specs");
            if (specs.Count > MaxBatchCreate)
                return Err($"too many objects ({specs.Count}); max {MaxBatchCreate} — generate large layouts from a MonoBehaviour script instead");

            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName("MCP Create GameObjects");
            int undoGroup = Undo.GetCurrentGroup();

            int created = 0, failed = 0;
            var paths = new JArray();
            var errors = new JArray();
            GameObject last = null;
            for (int i = 0; i < specs.Count; i++)
            {
                if (!(specs[i] is JObject spec))
                {
                    failed++;
                    if (errors.Count < MaxBatchReport)
                        errors.Add(new JObject { ["index"] = i, ["error"] = "spec must be a JSON object" });
                    continue;
                }
                var go = CreateOne(spec, out var error);
                if (go == null)
                {
                    failed++;
                    if (errors.Count < MaxBatchReport)
                        errors.Add(new JObject { ["index"] = i, ["name"] = (string)spec["name"], ["error"] = error });
                    continue;
                }
                created++;
                last = go;
                if (paths.Count < MaxBatchReport) paths.Add(GetPath(go.transform));
            }
            Undo.CollapseUndoOperations(undoGroup); // 배치 전체가 Ctrl+Z 한 번

            if (last != null)
            {
                Selection.activeGameObject = last;
                EditorSceneManager.MarkSceneDirty(last.scene);
            }
            var result = new JObject { ["created"] = created, ["failed"] = failed, ["paths"] = paths };
            if (created > paths.Count) result["note"] = $"paths lists first {paths.Count} of {created}";
            if (failed > 0) result["errors"] = errors;
            return Ok(result);
        }

        static JObject CmdModifyGameObject(JObject p)
        {
            if (EditorApplication.isPlaying) return Err("cannot modify GameObjects while in play mode");
            var go = FindGameObject((string)p["target"]);
            if (go == null) return Err($"GameObject not found: {(string)p["target"]}");

            // Resolve every fallible reference before recording or applying any
            // mutation. A missing parent must leave the object entirely unchanged.
            Transform requestedParent = null;
            bool changeParent = p["parent"] != null;
            if (changeParent)
            {
                string parentPath = (string)p["parent"];
                if (!string.IsNullOrEmpty(parentPath))
                {
                    var parent = FindGameObject(parentPath);
                    if (parent == null) return Err($"parent not found: {parentPath}");
                    requestedParent = parent.transform;
                }
            }
            Undo.RecordObject(go.transform, "MCP Modify GameObject");
            Undo.RecordObject(go, "MCP Modify GameObject");

            if (p["name"] != null) go.name = (string)p["name"];
            if (p["active"] != null) go.SetActive((bool)p["active"]);
            if (changeParent) go.transform.SetParent(requestedParent, true);
            ApplyTransform(go.transform, p);
            EditorSceneManager.MarkSceneDirty(go.scene);
            return Ok(new JObject { ["path"] = GetPath(go.transform) });
        }

        static JObject CmdDeleteGameObject(JObject p)
        {
            if (EditorApplication.isPlaying) return Err("cannot delete GameObjects while in play mode");
            var go = FindGameObject((string)p["target"]);
            if (go == null) return Err($"GameObject not found: {(string)p["target"]}");
            var scene = go.scene;
            Undo.DestroyObjectImmediate(go);
            EditorSceneManager.MarkSceneDirty(scene);
            return Ok(new JObject { ["deleted"] = true });
        }

        static JObject CmdAddComponent(JObject p)
        {
            if (EditorApplication.isPlaying) return Err("cannot add components while in play mode");
            var go = FindGameObject((string)p["target"]);
            if (go == null) return Err($"GameObject not found: {(string)p["target"]}");
            string typeName = (string)p["component_type"];
            var type = FindType(typeName);
            if (type == null) return Err($"component type not found: {typeName}");
            if (!typeof(Component).IsAssignableFrom(type)) return Err($"{typeName} is not a Component");
            bool allowMultiple = (bool?)p["allow_multiple"] ?? false;
            var existing = go.GetComponent(type);
            if (existing != null && !allowMultiple)
            {
                return Ok(new JObject
                {
                    ["added"] = type.FullName,
                    ["path"] = GetPath(go.transform),
                    ["alreadyPresent"] = true,
                });
            }
            var comp = Undo.AddComponent(go, type);
            EditorSceneManager.MarkSceneDirty(go.scene);
            return Ok(new JObject
            {
                ["added"] = type.FullName,
                ["path"] = GetPath(go.transform),
                ["alreadyPresent"] = false,
            });
        }

        static JObject CmdRemoveComponent(JObject p)
        {
            if (EditorApplication.isPlaying) return Err("cannot remove components while in play mode");
            var go = FindGameObject((string)p["target"]);
            if (go == null) return Err($"GameObject not found: {(string)p["target"]}");
            string typeName = (string)p["component_type"];
            var type = FindType(typeName);
            if (type == null) return Err($"component type not found: {typeName}");
            if (type == typeof(Transform) || typeof(Transform).IsAssignableFrom(type))
                return Err("Transform cannot be removed");
            if (!typeof(Component).IsAssignableFrom(type)) return Err($"{typeName} is not a Component");

            bool removeAll = (bool?)p["remove_all"] ?? false;
            var matches = go.GetComponents(type).Where(c => c != null).ToArray();
            if (matches.Length == 0) return Err($"component '{typeName}' not found on {go.name}");
            int count = removeAll ? matches.Length : 1;
            for (int i = 0; i < count; i++) Undo.DestroyObjectImmediate(matches[i]);
            EditorSceneManager.MarkSceneDirty(go.scene);
            return Ok(new JObject
            {
                ["removed"] = count,
                ["component"] = type.FullName,
                ["path"] = GetPath(go.transform),
            });
        }

        static JObject CmdSetComponentProperty(JObject p)
        {
            if (EditorApplication.isPlaying) return Err("cannot set component properties while in play mode");
            var go = FindGameObject((string)p["target"]);
            if (go == null) return Err($"GameObject not found: {(string)p["target"]}");
            string compName = (string)p["component_type"];
            string propName = (string)p["property"];
            var comp = go.GetComponents<Component>().FirstOrDefault(
                c => c != null && (c.GetType().Name == compName || c.GetType().FullName == compName));
            if (comp == null) return Err($"component '{compName}' not found on {go.name}");

            var type = comp.GetType();
            var value = p["value"];
            Undo.RecordObject(comp, "MCP Set Property");

            var prop = type.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance)
                       ?? type.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop != null && prop.CanWrite)
            {
                prop.SetValue(comp, ConvertValue(value, prop.PropertyType));
            }
            else
            {
                var field = type.GetField(propName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                            ?? type.GetField(propName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (field == null) return Err($"no writable property or field '{propName}' on {type.Name}");
                field.SetValue(comp, ConvertValue(value, field.FieldType));
            }
            EditorUtility.SetDirty(comp);
            EditorSceneManager.MarkSceneDirty(go.scene);
            return Ok(new JObject { ["set"] = $"{type.Name}.{propName}" });
        }

        static JObject CmdCreateMaterial(JObject p)
        {
            if (EditorApplication.isPlaying) return Err("cannot create materials while in play mode");
            string name = (string)p["name"] ?? "McpMaterial";
            var shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            if (shader == null) return Err("no suitable shader found (URP Lit / Standard)");
            var mat = new Material(shader);

            if (p["color"] is JArray c && c.Count >= 3)
            {
                var color = new Color((float)c[0], (float)c[1], (float)c[2], c.Count > 3 ? (float)c[3] : 1f);
                if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
                if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);
            }

            const string folder = "Assets/Materials";
            if (!AssetDatabase.IsValidFolder(folder)) AssetDatabase.CreateFolder("Assets", "Materials");
            string assetPath = AssetDatabase.GenerateUniqueAssetPath($"{folder}/{name}.mat");
            AssetDatabase.CreateAsset(mat, assetPath);
            AssetDatabase.SaveAssets();

            string target = (string)p["target"];
            if (!string.IsNullOrEmpty(target))
            {
                var go = FindGameObject(target);
                if (go == null) return Err($"material created at {assetPath}, but target not found: {target}");
                var renderer = go.GetComponent<Renderer>();
                if (renderer == null) return Err($"material created at {assetPath}, but {target} has no Renderer");
                Undo.RecordObject(renderer, "MCP Assign Material");
                renderer.sharedMaterial = mat;
                EditorSceneManager.MarkSceneDirty(go.scene);
            }
            return Ok(new JObject { ["assetPath"] = assetPath, ["shader"] = shader.name });
        }

        static JObject CmdExecuteMenuItem(JObject p)
        {
            string path = (string)p["menu_path"];
            if (string.IsNullOrEmpty(path)) return Err("menu_path is required");
            bool ok = EditorApplication.ExecuteMenuItem(path);
            return ok ? Ok(new JObject { ["executed"] = path }) : Err($"menu item not found or disabled: {path}");
        }

        static JObject CmdReadConsole(JObject p)
        {
            int count = (int?)p["count"] ?? 50;
            string types = ((string)p["types"])?.ToLowerInvariant(); // e.g. "error,warning"
            var result = new JArray();
            lock (logLock)
            {
                for (int i = logBuffer.Count - 1; i >= 0 && result.Count < count; i--)
                {
                    var entry = logBuffer[i];
                    if (!string.IsNullOrEmpty(types) && !types.Contains(((string)entry["type"]).ToLowerInvariant()))
                        continue;
                    result.Add(entry);
                }
            }
            return Ok(new JObject { ["entries"] = result, ["totalBuffered"] = logBuffer.Count });
        }

        static JObject CmdOpenScene(JObject p)
        {
            string path = (string)p["path"];
            if (string.IsNullOrEmpty(path)) return Err("path is required");
            if (EditorApplication.isPlaying) return Err("cannot open scene while in play mode");
            var scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
            return Ok(new JObject { ["name"] = scene.name, ["path"] = scene.path });
        }

        static JObject CmdCreateScene(JObject p)
        {
            if (EditorApplication.isPlaying) return Err("cannot create a scene while in play mode");
            if (SceneManager.GetActiveScene().isDirty)
                return Err("active scene has unsaved changes; save it before creating a new scene");

            string path = ((string)p["path"] ?? "").Replace('\\', '/').TrimStart('/');
            if (!path.StartsWith("Assets/") || !path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) || path.Contains(".."))
                return Err("path must be a safe Assets/.../*.unity path");
            string template = ((string)p["template"] ?? "empty").ToLowerInvariant();
            NewSceneSetup setup;
            if (template == "empty") setup = NewSceneSetup.EmptyScene;
            else if (template == "basic") setup = NewSceneSetup.DefaultGameObjects;
            else return Err("template must be 'empty' or 'basic'");

            string projectRoot = Path.GetDirectoryName(Application.dataPath);
            string absolutePath = Path.GetFullPath(Path.Combine(projectRoot, path));
            if (!absolutePath.StartsWith(Path.GetFullPath(projectRoot) + Path.DirectorySeparatorChar))
                return Err("path escapes the Unity project");
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(path) != null || File.Exists(absolutePath))
                return Err($"scene already exists: {path}");
            Directory.CreateDirectory(Path.GetDirectoryName(absolutePath));

            var scene = EditorSceneManager.NewScene(setup, NewSceneMode.Single);
            if (!EditorSceneManager.SaveScene(scene, path, false))
                return Err($"could not save scene: {path}");
            AssetDatabase.Refresh();
            return Ok(new JObject { ["name"] = scene.name, ["path"] = scene.path, ["template"] = template });
        }

        static JObject CmdSaveScene()
        {
            if (EditorApplication.isPlaying) return Err("cannot save scene while in play mode");
            bool saved = EditorSceneManager.SaveOpenScenes();
            return Ok(new JObject { ["saved"] = saved, ["scene"] = SceneManager.GetActiveScene().path });
        }

        static JObject CmdListAssets(JObject p)
        {
            string filter = (string)p["filter"] ?? "";
            string folder = (string)p["folder"];
            int limit = Mathf.Clamp((int?)p["limit"] ?? 30, 1, 100);
            string[] guids = string.IsNullOrEmpty(folder)
                ? AssetDatabase.FindAssets(filter, new[] { "Assets" })
                : AssetDatabase.FindAssets(filter, new[] { folder });
            var paths = new JArray();
            foreach (var guid in guids.Take(limit))
                paths.Add(AssetDatabase.GUIDToAssetPath(guid));
            return Ok(new JObject { ["count"] = guids.Length, ["shown"] = paths.Count, ["paths"] = paths });
        }

        static JObject CmdScreenshot(JObject p)
        {
            string view = ((string)p["view"] ?? "game").ToLowerInvariant();
            int w = (int?)p["width"] ?? 1280;
            int h = (int?)p["height"] ?? 720;
            string path = (string)p["output_path"];
            if (string.IsNullOrEmpty(path))
                path = Path.Combine(Path.GetTempPath(), $"unity_mcp_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            path = Path.GetFullPath(path);
            string outputDirectory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(outputDirectory)) Directory.CreateDirectory(outputDirectory);

            Camera src;
            if (view == "scene")
            {
                var sv = SceneView.lastActiveSceneView;
                src = sv != null ? sv.camera : null;
                if (src == null) return Err("no active Scene view");
            }
            else
            {
                src = Camera.main;
                if (src == null) src = UnityEngine.Object.FindFirstObjectByType<Camera>();
                if (src == null) return Err("no camera in the scene");
            }

            var go = new GameObject("McpCaptureCamera") { hideFlags = HideFlags.HideAndDontSave };
            RenderTexture rt = null;
            Texture2D tex = null;
            try
            {
                var cam = go.AddComponent<Camera>();
                cam.CopyFrom(src);
                cam.transform.SetPositionAndRotation(src.transform.position, src.transform.rotation);
                cam.targetTexture = null;
                cam.enabled = false;

                rt = new RenderTexture(w, h, 24);
                bool rendered = false;
                try
                {
                    var request = new RenderPipeline.StandardRequest { destination = rt };
                    if (RenderPipeline.SupportsRenderRequest(cam, request))
                    {
                        RenderPipeline.SubmitRenderRequest(cam, request);
                        rendered = true;
                    }
                }
                catch { }
                if (!rendered)
                {
                    cam.targetTexture = rt;
                    cam.Render();
                    cam.targetTexture = null;
                }

                var prevActive = RenderTexture.active;
                RenderTexture.active = rt;
                tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
                tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                tex.Apply();
                RenderTexture.active = prevActive;

                File.WriteAllBytes(path, tex.EncodeToPNG());
                return Ok(new JObject { ["path"] = path, ["width"] = w, ["height"] = h, ["view"] = view });
            }
            finally
            {
                if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
                if (rt != null) { rt.Release(); UnityEngine.Object.DestroyImmediate(rt); }
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        // ---------------------------------------------------------------- input simulation

        // KeyboardState is a full-device snapshot: queueing a state with only key B
        // releases a previously held key A. So the bridge tracks the held set and
        // always queues the union.
        static readonly HashSet<Key> heldKeys = new HashSet<Key>();
        static readonly List<KeyValuePair<Key, double>> pendingReleases = new List<KeyValuePair<Key, double>>();
        static bool gameViewFocused;

        // Friendly aliases the local model is likely to emit; everything else goes
        // through Enum.TryParse<Key> (so "leftArrow", "space", "a", "digit1" work).
        static readonly Dictionary<string, Key> keyAliases = new Dictionary<string, Key>(StringComparer.OrdinalIgnoreCase)
        {
            ["left"] = Key.LeftArrow, ["right"] = Key.RightArrow,
            ["up"] = Key.UpArrow, ["down"] = Key.DownArrow,
            ["esc"] = Key.Escape, ["return"] = Key.Enter,
            ["spacebar"] = Key.Space, ["shift"] = Key.LeftShift,
            ["ctrl"] = Key.LeftCtrl, ["alt"] = Key.LeftAlt,
            ["1"] = Key.Digit1, ["2"] = Key.Digit2, ["3"] = Key.Digit3, ["4"] = Key.Digit4, ["5"] = Key.Digit5,
            ["6"] = Key.Digit6, ["7"] = Key.Digit7, ["8"] = Key.Digit8, ["9"] = Key.Digit9, ["0"] = Key.Digit0,
        };

        static void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingPlayMode || change == PlayModeStateChange.EnteredEditMode)
            {
                heldKeys.Clear();
                pendingReleases.Clear();
                gameViewFocused = false;
            }
        }

        static JObject CmdSendKey(JObject p)
        {
            if (!EditorApplication.isPlaying) return Err("send_key requires play mode (unity_play_mode action=\"play\" first)");
            if (Keyboard.current == null) return Err("no Keyboard device found (Input System)");

            string keyName = ((string)p["key"] ?? "").Trim();
            if (keyName.Length == 0) return Err("key is required, e.g. \"leftArrow\", \"space\", \"a\"");
            if (!keyAliases.TryGetValue(keyName, out var key) && !Enum.TryParse(keyName, true, out key))
                return Err($"unknown key '{keyName}' (use Input System Key names: leftArrow, rightArrow, space, a, digit1, ...)");
            if (key == Key.None) return Err("key must not be None");

            string action = ((string)p["action"] ?? "tap").ToLowerInvariant();
            double duration = Math.Min(Math.Max((double?)p["duration"] ?? 0.15, 0.02), 5.0);

            EnsureGameViewFocus();

            switch (action)
            {
                case "press":
                    heldKeys.Add(key);
                    pendingReleases.RemoveAll(r => r.Key == key);
                    QueueHeldState();
                    break;
                case "release":
                    heldKeys.Remove(key);
                    pendingReleases.RemoveAll(r => r.Key == key);
                    QueueHeldState();
                    break;
                case "tap":
                    heldKeys.Add(key);
                    pendingReleases.RemoveAll(r => r.Key == key);
                    pendingReleases.Add(new KeyValuePair<Key, double>(key, EditorApplication.timeSinceStartup + duration));
                    QueueHeldState();
                    break;
                default:
                    return Err("action must be 'tap', 'press' or 'release'");
            }
            return Ok(new JObject
            {
                ["key"] = key.ToString(),
                ["action"] = action,
                ["held"] = new JArray(heldKeys.Select(k => k.ToString())),
                ["pendingReleases"] = PendingReleaseJson(),
            });
        }

        static JArray PendingReleaseJson()
        {
            double now = EditorApplication.timeSinceStartup;
            return new JArray(pendingReleases.Select(item => new JObject
            {
                ["key"] = item.Key.ToString(),
                ["secondsRemaining"] = Math.Max(0.0, item.Value - now),
            }));
        }

        static JObject CmdGetInputState()
        {
            return Ok(new JObject
            {
                ["isPlaying"] = EditorApplication.isPlaying,
                ["keyboardAvailable"] = Keyboard.current != null,
                ["held"] = new JArray(heldKeys.Select(k => k.ToString())),
                ["pendingReleases"] = PendingReleaseJson(),
            });
        }

        static void QueueHeldState()
        {
            var state = new KeyboardState(heldKeys.ToArray());
            InputSystem.QueueStateEvent(Keyboard.current, state);
        }

        // Tap releases are consumed from the editor update loop so the request itself
        // can respond immediately (one request, one response — protocol unchanged).
        static void ProcessPendingReleases()
        {
            if (pendingReleases.Count == 0) return;
            if (!EditorApplication.isPlaying || Keyboard.current == null)
            {
                heldKeys.Clear();
                pendingReleases.Clear();
                return;
            }
            double now = EditorApplication.timeSinceStartup;
            bool changed = false;
            for (int i = pendingReleases.Count - 1; i >= 0; i--)
            {
                if (pendingReleases[i].Value > now) continue;
                heldKeys.Remove(pendingReleases[i].Key);
                pendingReleases.RemoveAt(i);
                changed = true;
            }
            if (changed) QueueHeldState();
        }

        // With the default "respect Game View focus" input setting, keyboard events
        // only reach the player loop while the Game View has editor focus.
        static void EnsureGameViewFocus()
        {
            if (gameViewFocused) return;
            try
            {
                var gameViewType = Type.GetType("UnityEditor.GameView,UnityEditor");
                if (gameViewType != null)
                {
                    EditorWindow.GetWindow(gameViewType).Focus();
                    gameViewFocused = true;
                }
            }
            catch { }
        }

        // ---------------------------------------------------------------- helpers

        static void ApplyTransform(Transform t, JObject p)
        {
            if (TryVec3(p["position"], out var pos)) t.localPosition = pos;
            if (TryVec3(p["rotation"], out var rot)) t.localEulerAngles = rot;
            if (TryVec3(p["scale"], out var scale)) t.localScale = scale;
        }

        static bool TryVec3(JToken token, out Vector3 v)
        {
            v = default;
            if (token is JArray a && a.Count >= 3)
            {
                v = new Vector3((float)a[0], (float)a[1], (float)a[2]);
                return true;
            }
            return false;
        }

        static JArray Vec3ToJArray(Vector3 v) => new JArray(v.x, v.y, v.z);

        static string GetPath(Transform t)
        {
            var sb = new StringBuilder(t.name);
            while (t.parent != null)
            {
                t = t.parent;
                sb.Insert(0, t.name + "/");
            }
            return sb.ToString();
        }

        // Finds a scene GameObject by hierarchy path ("Parent/Child") or by name
        // (first match, depth-first). Includes inactive objects.
        static GameObject FindGameObject(string target)
        {
            if (string.IsNullOrEmpty(target)) return null;
            var segs = target.Split('/');
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                foreach (var root in scene.GetRootGameObjects())
                {
                    if (root.name != segs[0]) continue;
                    Transform t = root.transform;
                    bool ok = true;
                    for (int s = 1; s < segs.Length && ok; s++)
                    {
                        t = t.Find(segs[s]);
                        if (t == null) ok = false;
                    }
                    if (ok && t != null) return t.gameObject;
                }
            }
            if (segs.Length == 1)
            {
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var scene = SceneManager.GetSceneAt(i);
                    if (!scene.isLoaded) continue;
                    foreach (var root in scene.GetRootGameObjects())
                    {
                        var found = FindByNameRecursive(root.transform, target);
                        if (found != null) return found.gameObject;
                    }
                }
            }
            return null;
        }

        static Transform FindByNameRecursive(Transform t, string name)
        {
            if (t.name == name) return t;
            foreach (Transform child in t)
            {
                var found = FindByNameRecursive(child, name);
                if (found != null) return found;
            }
            return null;
        }

        static Type FindType(string name)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(name, false);
                if (t != null) return t;
            }
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch { continue; }
                foreach (var t in types)
                    if (t.Name == name && typeof(Component).IsAssignableFrom(t))
                        return t;
            }
            return null;
        }

        static object ConvertValue(JToken token, Type type)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            if (type == typeof(Vector2) && token is JArray a2 && a2.Count >= 2)
                return new Vector2((float)a2[0], (float)a2[1]);
            if (type == typeof(Vector3) && TryVec3(token, out var v3))
                return v3;
            if (type == typeof(Vector4) && token is JArray a4 && a4.Count >= 4)
                return new Vector4((float)a4[0], (float)a4[1], (float)a4[2], (float)a4[3]);
            if (type == typeof(Quaternion) && token is JArray aq)
                return aq.Count >= 4
                    ? new Quaternion((float)aq[0], (float)aq[1], (float)aq[2], (float)aq[3])
                    : Quaternion.Euler((float)aq[0], (float)aq[1], (float)aq[2]);
            if (type == typeof(Color) && token is JArray ac && ac.Count >= 3)
                return new Color((float)ac[0], (float)ac[1], (float)ac[2], ac.Count > 3 ? (float)ac[3] : 1f);
            if (type.IsEnum)
                return Enum.Parse(type, token.ToString(), true);
            if (typeof(UnityEngine.Object).IsAssignableFrom(type))
            {
                string s = token.ToString();
                if (s.StartsWith("Assets/") || s.StartsWith("Packages/"))
                {
                    var asset = AssetDatabase.LoadAssetAtPath(s, type);
                    if (asset != null) return asset;
                }
                var go = FindGameObject(s);
                if (go != null)
                {
                    if (type == typeof(GameObject)) return go;
                    var comp = go.GetComponent(type);
                    if (comp != null) return comp;
                }
                throw new ArgumentException($"could not resolve '{s}' as {type.Name} (asset path or scene object)");
            }
            return token.ToObject(type);
        }
    }
}
