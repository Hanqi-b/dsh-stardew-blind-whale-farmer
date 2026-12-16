import json
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import Mock, patch

from check_spring import inspect_run
from summer import Nightfall, Summer, batch_args, select_batch


class SummerTest(unittest.TestCase):
    def test_batches_keep_entry_aisles_and_never_repeat_seeds(self):
        args = dict(layout="..++.++\nE======\n++.++..", x1=18, y1=10, mode="preview", scarecrow=True)
        target = {(x + 18, y + 10) for y, row in enumerate(args["layout"].splitlines())
                  for x, c in enumerate(row) if c == "+"}
        farm = {"soil": ["b" * 40] * 13, "player": [18, 11]}
        farm["soil"][10] = "s" * 40
        pending = target.copy()
        for limit in (3, 3, 2):
            chosen = select_batch(farm, pending, limit)
            part = batch_args({"prepare_field": args}, chosen)
            self.assertEqual(part["layout"].splitlines()[1], "E======")
            self.assertTrue(part["scarecrow"])
            plants = {(x + 18, y + 10) for y, row in enumerate(part["layout"].splitlines())
                      for x, c in enumerate(row) if c == "+"}
            self.assertEqual(chosen, plants)
            self.assertEqual(len(plants), limit)
            self.assertLessEqual(plants, pending)
            pending -= plants
        self.assertFalse(pending)

    def test_no_execution_if_actual_coverage_lost(self):
        g = Summer.__new__(Summer)
        g.step = Mock(return_value="失败：现场稻草人已移动，有种植格失去保护")
        plan = {"prepare_field": dict(layout="E+", x1=8, y1=0, mode="preview", scarecrow=True)}
        with self.assertRaisesRegex(RuntimeError, "失去保护"):
            g.sow(plan, {(9, 0)})
        g.step.assert_called_once_with("prepare_field", **plan["prepare_field"])

    def test_midnight_keeps_unfinished_work_for_tomorrow(self):
        g = Summer.__new__(Summer)
        g.day, g.state = 1, {"t": 1440}
        g.step = Mock(side_effect=lambda *args, **kw: g.state.update(day=2, t=360))
        with self.assertRaises(Nightfall):
            g.finish_batch("失败：农场已到 24:00，停止农活，请回屋睡觉\nprepare_field mode=resume plan_id=13")
        g.overnight()
        g.step.assert_called_once_with("sleep", force=False)
        self.assertEqual((g.day, g.steps), (2, 0))

    @patch("summer.tool", return_value="开田待办：plan 11（Farm）（prepare_field mode=resume plan_id=11）")
    @patch("summer.layout", return_value={"planned_blocked": [[8, 9]]})
    def test_pet_moves_after_waiting_on_same_saved_plan(self, layout, tool):
        g = Summer.__new__(Summer)
        g.state = {"t": 1110, "stamina": 140}
        blocked = "失败：站位有变化，或有人、动物挡住了目标格（prepare_field mode=resume plan_id=11）"
        g.step = Mock(side_effect=[blocked, "成功：等了10分钟", "成功：实际种下1格"])
        layout.return_value.update(hops=[], dry=[])
        args = dict(layout="E+", x1=7, y1=9, mode="preview", scarecrow=True, seed="啤酒花种子")
        with TemporaryDirectory() as tmp:
            g.folder = Path(tmp)
            cmd = dict(command="prepare_field", args=dict(args, mode="execute"))
            (g.folder / "trace.jsonl").write_text(json.dumps(cmd) + "\n")
            plan = {"prepare_field": args, "protected_tiles": [[8, 9]]}
            with self.assertRaisesRegex(RuntimeError, "不匹配"):
                g.recover_batch(plan, {(7, 9)})
            g.step.assert_not_called()
            g.recover_batch(plan, {(8, 9)})
        self.assertEqual([c.args[0] for c in g.step.call_args_list],
                         ["prepare_field", "wait", "prepare_field"])
        for c in g.step.call_args_list:
            if c.args[0] == "prepare_field":
                self.assertEqual(c.kwargs, dict(mode="resume", plan_id=11))

    @patch("summer.layout")
    def test_pet_detour_preserves_the_whole_pending_batch(self, layout):
        g = Summer.__new__(Summer)
        g.state = {"t": 1110, "stamina": 140}
        plan = {"protected_tiles": [[1, 0], [2, 0], [3, 0], [4, 0]]}
        farm = dict(hops=[[1, 0]], dry=[], planned_blocked=[[2, 0], [3, 0]],
                    player=[0, 0], soil=["sssss"])
        layout.side_effect = [farm, {"hops": [[1, 0], [4, 0]]}]
        g.sow = Mock()
        g.step = Mock(return_value="成功：已完成")
        g.finish_batch("失败：站位有变化（prepare_field mode=resume plan_id=11）", plan)
        g.sow.assert_called_once_with(plan, {(4, 0)}, detour=False)
        g.step.assert_called_once_with("prepare_field", mode="resume", plan_id=11)

    @patch("summer.layout")
    @patch("summer.saved_field")
    def test_wrong_plot_cannot_be_counted_as_complete(self, saved, layout):
        plots = [(x,y) for x in range(20) for y in range(20)]
        saved.return_value = set(), {(x,y) for x in range(0,21,5) for y in range(0,21,5)}
        g = Summer.__new__(Summer)
        g.day, g.save = 2, None
        g.state = {"t": 360}
        g.resolve = g.travel = g.preview = Mock()
        layout.return_value = dict(planned_blocked=[], hops=plots[:-1] + [(55, 55)], dry=[], equipment={"seeds": 0})
        with TemporaryDirectory() as tmp:
            g.folder = Path(tmp)
            (g.folder / "summer-design.json").write_text(json.dumps(dict(
                protected_tiles=plots, scarecrows_to_place=[], aisles=[], prepare_field={}
            )))
            with self.assertRaisesRegex(RuntimeError, "实种"):
                g.plant()

    def test_finish_requires_final_check(self):
        state = dict(season="summer", day=3, clock="11:20", cash=19492)
        with TemporaryDirectory() as tmp:
            trace = Path(tmp) / "trace.jsonl"
            trace.write_text(json.dumps(dict(ts=1, after=state)) + "\n")
            self.assertEqual(inspect_run(trace, False, 3)["status"], "stopped")
            with trace.open("a") as stream:
                print(json.dumps(dict(ts=2, hops_done=state, protected=400, dry=0)), file=stream)
            result = inspect_run(trace, False, 3)
            self.assertEqual((result["status"], result["event"]), ("finished", "hops_done"))
