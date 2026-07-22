import unittest
from pathlib import Path
from unittest import mock

import server


class ServerToolTests(unittest.TestCase):
    def test_add_component_is_idempotent_by_default(self):
        with mock.patch.object(server, "_send", return_value="ok") as send:
            self.assertEqual(server.unity_add_component("Player", "Rigidbody"), "ok")
        send.assert_called_once_with("add_component", {
            "target": "Player", "component_type": "Rigidbody", "allow_multiple": False,
        })

    def test_remove_component_and_input_state_commands(self):
        with mock.patch.object(server, "_send", return_value="ok") as send:
            server.unity_remove_component("Main Camera", "SideScrollerCamera", True)
            server.unity_get_input_state()
        self.assertEqual(send.call_args_list[0].args, (
            "remove_component",
            {"target": "Main Camera", "component_type": "SideScrollerCamera", "remove_all": True},
        ))
        self.assertEqual(send.call_args_list[1].args, ("get_input_state",))


class BridgeSourceTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.source = (Path(__file__).parents[1] / "UnityBridge" / "UnityMcpBridge.cs").read_text(
            encoding="utf-8"
        )

    def test_play_mode_guards_precede_editor_mutations(self):
        self.assertIn('cannot modify GameObjects while in play mode', self.source)
        self.assertIn('cannot add components while in play mode', self.source)
        self.assertIn('cannot set component properties while in play mode', self.source)

    def test_new_bridge_capabilities_exist(self):
        self.assertIn('case "remove_component": return CmdRemoveComponent(p);', self.source)
        self.assertIn('case "get_input_state": return CmdGetInputState();', self.source)
        self.assertIn("Directory.CreateDirectory(outputDirectory)", self.source)
        self.assertIn('["alreadyPresent"] = true', self.source)


if __name__ == "__main__":
    unittest.main()
