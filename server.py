"""Unity Editor MCP server.

Relays tool calls over TCP to the UnityMcpBridge editor script running inside
the Unity Editor (Assets/Editor/McpBridge/UnityMcpBridge.cs in the Unity project).

Protocol: one JSON line per connection.
  request : {"command": "...", "params": {...}}\n
  response: {"status": "ok", "result": {...}} | {"status": "error", "error": "..."}
"""

import json
import os
import socket
from typing import Optional

from mcp.server.fastmcp import FastMCP

HOST = os.environ.get("UNITY_MCP_HOST", "127.0.0.1")
PORT = int(os.environ.get("UNITY_MCP_PORT", "8722"))

mcp = FastMCP("unity")


def _send(command: str, params: Optional[dict] = None, timeout: float = 30.0) -> str:
    """Send one command to the Unity bridge and return the raw JSON response."""
    payload = json.dumps({"command": command, "params": params or {}}, ensure_ascii=False)
    try:
        with socket.create_connection((HOST, PORT), timeout=timeout) as sock:
            sock.settimeout(timeout)
            sock.sendall(payload.encode("utf-8") + b"\n")
            buf = b""
            while b"\n" not in buf:
                chunk = sock.recv(65536)
                if not chunk:
                    break
                buf += chunk
    except (OSError, socket.timeout) as e:
        return json.dumps({
            "status": "error",
            "error": (
                f"Cannot reach the Unity bridge on {HOST}:{PORT} ({e}). "
                "Make sure the Unity Editor is running with the McpBridge script compiled "
                "(the Console should show '[McpBridge] Listening'). If the script was just "
                "added, focus the Unity window once so it compiles."
            ),
        }, ensure_ascii=False)
    if not buf:
        return json.dumps({"status": "error", "error": "Empty response from Unity bridge."})
    return buf.split(b"\n", 1)[0].decode("utf-8")


def _clean(params: dict) -> dict:
    return {k: v for k, v in params.items() if v is not None}


@mcp.tool()
def unity_ping() -> str:
    """Check that the Unity Editor bridge is alive. Returns Unity version, project name and path."""
    return _send("ping")


@mcp.tool()
def unity_get_state() -> str:
    """Get editor state: play/pause mode, compiling status, active scene, current selection."""
    return _send("get_state")


@mcp.tool()
def unity_get_hierarchy(max_depth: int = 32) -> str:
    """Get the hierarchy of all loaded scenes as a tree of GameObjects with their component type names."""
    return _send("get_hierarchy", {"max_depth": max_depth})


@mcp.tool()
def unity_get_gameobject(target: str) -> str:
    """Get details of one GameObject: transform, tag, layer, and per-component serialized data.

    target: hierarchy path like "Parent/Child" or just a name (first match, includes inactive).
    """
    return _send("get_gameobject", {"target": target})


@mcp.tool()
def unity_create_gameobject(
    name: str,
    primitive: Optional[str] = None,
    parent: Optional[str] = None,
    position: Optional[list[float]] = None,
    rotation: Optional[list[float]] = None,
    scale: Optional[list[float]] = None,
) -> str:
    """Create a GameObject in the active scene (with Undo support).

    primitive: optional - Cube, Sphere, Capsule, Cylinder, Plane, or Quad. Omit for an empty GameObject.
    parent: hierarchy path of the parent object.
    position/rotation/scale: [x, y, z] local values; rotation is euler angles in degrees.
    """
    return _send("create_gameobject", _clean({
        "name": name, "primitive": primitive, "parent": parent,
        "position": position, "rotation": rotation, "scale": scale,
    }))


@mcp.tool()
def unity_create_gameobjects(objects: list[dict]) -> str:
    """Create MANY GameObjects in ONE call. Always use this instead of repeated
    unity_create_gameobject calls when creating 3 or more similar objects
    (rows, walls, grids, boards).

    objects: list of specs, each with the same fields as unity_create_gameobject:
    {"name": str, "primitive": "Cube|Sphere|Capsule|Cylinder|Plane|Quad"?,
     "parent": str?, "position": [x,y,z]?, "rotation": [x,y,z]?, "scale": [x,y,z]?}
    Objects are created in order: an earlier item (e.g. an empty "Board") can be
    the parent of later items. Give each object a unique name (e.g. "Cell_3_7").
    Failures are reported per index; the rest are still created.
    For very large layouts (50+ objects) prefer generating them from a
    MonoBehaviour script in Awake()/Start() instead — zero tool calls.
    """
    return _send("create_gameobjects", {"objects": objects}, timeout=60.0)


@mcp.tool()
def unity_modify_gameobject(
    target: str,
    name: Optional[str] = None,
    active: Optional[bool] = None,
    parent: Optional[str] = None,
    position: Optional[list[float]] = None,
    rotation: Optional[list[float]] = None,
    scale: Optional[list[float]] = None,
) -> str:
    """Modify a GameObject: rename, enable/disable, reparent (empty string = move to root), or set local transform."""
    return _send("modify_gameobject", _clean({
        "target": target, "name": name, "active": active, "parent": parent,
        "position": position, "rotation": rotation, "scale": scale,
    }))


@mcp.tool()
def unity_delete_gameobject(target: str) -> str:
    """Delete a GameObject from the scene (with Undo support)."""
    return _send("delete_gameobject", {"target": target})


@mcp.tool()
def unity_add_component(target: str, component_type: str, allow_multiple: bool = False) -> str:
    """Add a component to a GameObject by type name.

    Idempotent by default: if the component already exists, returns it with
    ``alreadyPresent=true`` instead of adding a duplicate. Set allow_multiple
    only when duplicate components are intentionally required.
    """
    return _send("add_component", {
        "target": target, "component_type": component_type,
        "allow_multiple": allow_multiple,
    })


@mcp.tool()
def unity_remove_component(
    target: str, component_type: str, remove_all: bool = False,
) -> str:
    """Remove a component from a GameObject (with Undo support).

    Transform cannot be removed. By default only the first matching component
    is removed; set remove_all=true to remove accidental duplicates.
    """
    return _send("remove_component", {
        "target": target, "component_type": component_type, "remove_all": remove_all,
    })


@mcp.tool()
def unity_set_component_property(target: str, component_type: str, property: str, value: str) -> str:
    """Set a property or field on a component via reflection.

    value: JSON-encoded, e.g. "3.5", "true", "\\"text\\"", "[1, 2, 3]" (Vector3/Color),
    an enum name like "\\"Continuous\\"", an asset path like "\\"Assets/Materials/Red.mat\\"",
    or a scene object path for object references.
    Example: target="Cube", component_type="Rigidbody", property="mass", value="10".
    """
    try:
        parsed = json.loads(value)
    except (json.JSONDecodeError, TypeError):
        parsed = value  # treat as plain string
    return _send("set_component_property", {
        "target": target, "component_type": component_type,
        "property": property, "value": parsed,
    })


@mcp.tool()
def unity_create_material(
    name: str,
    color: Optional[list[float]] = None,
    target: Optional[str] = None,
) -> str:
    """Create a material asset under Assets/Materials (URP Lit) and optionally assign it to a target object's Renderer.

    color: [r, g, b] or [r, g, b, a], each 0..1.
    """
    return _send("create_material", _clean({"name": name, "color": color, "target": target}))


@mcp.tool()
def unity_play_mode(action: str) -> str:
    """Control editor play mode. action: "play", "pause", "unpause", or "stop".

    Note: entering/exiting play mode triggers a domain reload; give Unity a few seconds afterwards.
    """
    action = action.lower()
    if action == "play":
        return _send("play")
    if action == "pause":
        return _send("pause", {"paused": True})
    if action == "unpause":
        return _send("pause", {"paused": False})
    if action == "stop":
        return _send("stop")
    return json.dumps({"status": "error", "error": f"unknown action: {action}"})


@mcp.tool()
def unity_execute_menu_item(menu_path: str) -> str:
    """Execute any Unity editor menu item by path, e.g. "File/Save Project", "GameObject/Light/Directional Light"."""
    return _send("execute_menu_item", {"menu_path": menu_path})


@mcp.tool()
def unity_read_console(count: int = 50, types: Optional[str] = None) -> str:
    """Read recent Unity console log entries (newest first).

    types: optional comma-separated filter, e.g. "error,exception" or "warning".
    """
    return _send("read_console", _clean({"count": count, "types": types}))


@mcp.tool()
def unity_open_scene(path: str) -> str:
    """Open a scene by asset path, e.g. "Assets/Scenes/SampleScene.unity". Unsaved changes in the current scene are discarded."""
    return _send("open_scene", {"path": path})


@mcp.tool()
def unity_create_scene(path: str, template: str = "empty") -> str:
    """Create and save a new scene without opening a native Save dialog.

    path must be a new asset path under Assets/ and end in .unity. template is
    "empty" or "basic" (the latter adds Unity's default camera and light).
    The active scene must already be saved, so this tool never discards edits or
    waits for user interaction.
    """
    return _send("create_scene", {"path": path, "template": template})


@mcp.tool()
def unity_save_scene() -> str:
    """Save all open scenes."""
    return _send("save_scene")


@mcp.tool()
def unity_list_assets(filter: str, folder: Optional[str] = None, limit: int = 30) -> str:
    """Search project assets with an AssetDatabase filter, e.g. "t:Material", "t:Scene", "t:Prefab player".

    folder: optional folder to search under, e.g. "Assets/Prefabs". With no
    folder, searches only the project's Assets/ tree (never Packages/).
    limit: maximum paths returned (1..100, default 30). The response still
    includes the full match count.
    """
    return _send("list_assets", _clean({"filter": filter, "folder": folder, "limit": limit}))


@mcp.tool()
def unity_refresh_assets() -> str:
    """Refresh the AssetDatabase so externally added/edited files (e.g. C# scripts) are imported and compiled without focusing Unity."""
    return _send("refresh_assets", timeout=60.0)


@mcp.tool()
def unity_screenshot(
    view: str = "game",
    width: int = 1280,
    height: int = 720,
    output_path: Optional[str] = None,
) -> str:
    """Capture a screenshot from the main camera ("game") or the Scene view camera ("scene").

    Missing parent directories in output_path are created automatically.
    Returns the saved PNG path.
    """
    return _send("screenshot", _clean({
        "view": view, "width": width, "height": height, "output_path": output_path,
    }), timeout=60.0)


@mcp.tool()
def unity_send_key(key: str, action: str = "tap", duration: float = 0.15) -> str:
    """Simulate a keyboard key in play mode via the Input System (for gameplay verification).

    key: Input System Key name, e.g. "leftArrow", "rightArrow", "upArrow", "downArrow",
    "space", "a", "w", "digit1". action: "tap" (press then auto-release after
    `duration` seconds), "press" (hold until released), or "release".
    Requires play mode. Combos: press right → tap space → release right.
    """
    return _send("send_key", {"key": key, "action": action.lower(), "duration": duration})


@mcp.tool()
def unity_get_input_state() -> str:
    """Inspect simulated keyboard state: currently held keys and scheduled tap releases."""
    return _send("get_input_state")


if __name__ == "__main__":
    mcp.run()
