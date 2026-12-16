from importlib import import_module
import unittest


mcp = import_module("claude-stardew-mcp")


class DayHandoffTests(unittest.TestCase):
    def test_overnight_profession_choice_does_not_allow_morning_work(self):
        native_calls = []
        outcomes = {
            "sleep": "成功：睡下了，夜里技能升级要选职业",
            "choose_profession": "成功：选择了职业：护林人",
            "get_state": "时间：第1年夏11日 06:00",
            "collect_machines": "成功：收了树脂",
        }

        def send(message):
            name = message["params"]["name"]
            native_calls.append(name)
            return {"result": {"content": [{"type": "text", "text": outcomes[name]}]}}

        previous_day = mcp.day_action_guard("第1年夏10日", send)
        for tool in ("sleep", "choose_profession"):
            self.assertEqual(mcp.action_result({"tool": tool}, send=previous_day)["outcome"], "true")
        self.assertEqual(mcp.action_result({"tool": "collect_machines"}, send=previous_day)["outcome"], "false")
        self.assertEqual(mcp.action_result({"tool": "get_state"}, send=previous_day)["outcome"], "true")
        self.assertEqual(native_calls, ["sleep", "choose_profession", "get_state"])

        new_day = mcp.day_action_guard("第1年夏11日", send)
        self.assertEqual(mcp.action_result({"tool": "collect_machines"}, send=new_day)["outcome"], "true")

    def test_failed_sleep_still_allows_work_that_day(self):
        def send(message):
            text = "失败：现在才 16:00" if message["params"]["name"] == "sleep" else "成功：收了树脂"
            return {"result": {"content": [{"type": "text", "text": text}]}}

        dispatch = mcp.day_action_guard("第1年夏10日", send)
        self.assertEqual(mcp.action_result({"tool": "sleep"}, send=dispatch)["outcome"], "false")
        self.assertEqual(mcp.action_result({"tool": "collect_machines"}, send=dispatch)["outcome"], "true")
