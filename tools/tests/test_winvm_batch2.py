import sys
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import winvm_scenarios as scenarios


class Batch2WorkspaceTests(unittest.TestCase):
    def test_month_roundtrip_uses_one_workspace_and_selected_day(self):
        driver = Mock()
        driver.uia.return_value = [{"name": "CalTest AllDay Today"}]
        driver.wait_exact_window_open.return_value = {"Hwnd": 7}
        with patch.object(scenarios.time, "sleep"):
            scenarios._batch2_month_roundtrip(driver, "2026-12-23")
        ids = [c.kwargs.get("automation_id") for c in driver.click_uia.call_args_list]
        self.assertEqual(ids, ["WorkspaceToggle", "WorkspaceMonth", "WorkspaceDay-2026-12-23", "WorkspaceWeek", "WorkspaceToggle"])
        self.assertTrue(all(c.kwargs.get("title") == "CalDesk" for c in driver.click_uia.call_args_list))

    def test_delete_uses_editor_and_confirmation(self):
        driver = Mock()
        driver.assert_msgbox_and_click = Mock()
        scenarios._batch2_delete_event(driver, "event", False)
        self.assertEqual(driver.click_uia.call_args_list[0].kwargs.get("button", "left"), "left")
        self.assertEqual(driver.click_uia.call_args_list[1].kwargs["title"], "编辑事项")
        self.assertEqual(driver.click_uia.call_args_list[1].kwargs["name"], "删除")
        driver.assert_msgbox_and_click.assert_called_once_with("删除事项", ["No", "否"])


if __name__ == "__main__":
    unittest.main()
