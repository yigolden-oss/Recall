"""Supplemental Playwright checks. Point RECALL_TEST_AXE at a local axe.min.js."""
import os
from pathlib import Path
import unittest

from playwright.sync_api import expect

from browser import BrowserCase


@unittest.skipUnless(os.getenv("RECALL_TEST_AXE"), "requires a local axe-core script")
class Accessibility(BrowserCase):
    def view(self, theme, width, manage=True):
        page = self.open(manage)
        page.set_viewport_size({"width": width, "height": 600 if width == 320 else 800})
        page.emulate_media(color_scheme=theme, reduced_motion="reduce")
        expect(page.locator("html")).to_have_attribute("data-theme", theme.title())
        # Keep the audit script entirely outside the application and its asset root.
        page.evaluate(Path(os.environ["RECALL_TEST_AXE"]).read_text())
        return page

    def audit(self, page, name, ready):
        ready.first.wait_for()
        with self.subTest(view=name, width=page.viewport_size["width"],
                          theme=page.locator("html").get_attribute("data-theme")):
            self.assertEqual(0, page.evaluate("document.documentElement.scrollWidth - innerWidth"))
            violations = page.evaluate("""async () => {
                await document.fonts.ready;
                const result = await axe.run({runOnly: {type: "tag", values: [
                    "wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa", "best-practice"
                ]}});
                return result.violations.map(v => [v.id, v.nodes.slice(0, 3).map(n =>
                    [n.target, n.failureSummary]
                )]);
            }""")
            self.assertEqual([], violations)

    def test_first_use(self):
        with self.serve():
            for theme, width in [("light", 1280), ("dark", 320)]:
                page = self.view(theme, width, manage=False)
                self.audit(page, "read only", page.get_by_role("heading", name="No collections yet"))
                page.close()
                page = self.view(theme, width)
                create = page.get_by_text("Create collection", exact=True).first
                self.audit(page, "welcome", create)
                create.click()
                self.audit(page, "create collection", page.locator(".prompt-content"))
                page.close()

    def test_progress(self):
        import fcntl
        self.cli("collection", "create", "Library")
        note = self.cwd / "entry.txt"
        note.write_text("Original")
        self.cli("add", "Library", note)
        note.write_text("Revision")
        with self.serve():
            page = self.view("light", 1280)
            with next((self.home / "indexes").glob("*/lease")).open("rb") as lock:
                fcntl.flock(lock, fcntl.LOCK_SH)
                page.get_by_text("Update from file", exact=True).click()
                page.locator(".prompt-content input").fill(str(note))
                page.locator(".prompt-content").get_by_role("button", name="Update from file").click()
                progress = page.get_by_role("progressbar", name="Updating index")
                self.audit(page, "progress", progress)
                page.set_viewport_size({"width": 320, "height": 600})
                self.audit(page, "narrow progress", progress)
            expect(page.locator(".operation")).to_contain_text("rev 2")
            page.close()

    def test_workspace(self):
        self.cli("collection", "create", "Library")
        folder = self.cwd / "handbook"
        folder.mkdir()
        (folder / "Notes.md").write_text("# Sessions\n\n## Account access\n\n- Sign in\n- Sign out")
        (folder / "Schedule.txt").write_text("Office hours")
        self.cli("add", "Library", folder)

        with self.serve():
            for theme in ["light", "dark"]:
                for width in [1280, 320]:
                    page = self.view(theme, width)

                    def navigate(tab):
                        if width == 320:
                            page.locator(".compact-tabs summary").click()
                        page.get_by_role("navigation").get_by_role("link", name=tab, exact=True).click()

                    self.audit(page, "documents", page.locator(".record"))
                    page.locator(".picker summary").click()
                    self.audit(page, "picker", page.get_by_label("Filter collections"))
                    page.keyboard.press("Escape")
                    if width == 320:
                        page.get_by_label("More document actions").click()
                        self.audit(page, "overflow menu", page.locator(".more-menu .popover"))
                        page.keyboard.press("Escape")
                    page.locator(".record").first.click()
                    self.audit(page, "reader", page.locator(".formatted li"))
                    page.go_back()
                    navigate("Search")
                    page.get_by_label("Query").fill("Sessions")
                    page.get_by_label("Query").press("Enter")
                    self.audit(page, "search", page.locator(".result"))
                    navigate("Sync")
                    page.get_by_label("Absolute folder path").fill(str(folder))
                    page.get_by_role("button", name="Preview", exact=True).click()
                    self.audit(page, "sync", page.locator(".review"))
                    navigate("Collection")
                    self.audit(page, "collection", page.locator(".info-grid"))
                    page.locator(".card .danger").click()
                    self.audit(page, "remove collection", page.locator(".prompt-content"))
                    page.keyboard.press("Escape")
                    page.locator(".prompt-content").wait_for(state="detached")
                    page.locator(".models-link").click()
                    install = page.get_by_text("Install from folder", exact=True)
                    self.audit(page, "models", install)
                    install.click()
                    self.audit(page, "install model", page.locator(".prompt-content"))
                    page.keyboard.press("Escape")
                    page.locator(".prompt-content").wait_for(state="detached")
                    page.locator(".access summary").click()
                    self.audit(page, "access", page.locator(".access .popover"))
                    page.close()


if __name__ == "__main__":
    unittest.main()
