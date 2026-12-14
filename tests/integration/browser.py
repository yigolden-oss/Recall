"""Optional browser checks. Run against a published host with Playwright Chromium."""
from urllib.parse import urlsplit
import unittest

from playwright.sync_api import sync_playwright, expect

from web import Web


class Browser(Web):
    @classmethod
    def setUpClass(cls):
        cls.playwright = sync_playwright().start()
        cls.browser = cls.playwright.chromium.launch()

    @classmethod
    def tearDownClass(cls):
        cls.browser.close()
        cls.playwright.stop()

    def setUp(self):
        super().setUp()
        self.errors = []
        self.outbound = set()
        self.context = self.browser.new_context(viewport={"width": 1280, "height": 800})
        self.context.route("**/*", self.local)
        self.context.on("page", self.observe)
        self.addCleanup(self.context.close)

    def tearDown(self):
        self.assertFalse(self.outbound, self.outbound)
        self.assertFalse(self.errors, self.errors[:2])

    def local(self, route):
        url = urlsplit(route.request.url)
        if url.scheme in ["http", "https"] and f"{url.scheme}://{url.netloc}" != self.origin:
            self.outbound.add(url.hostname)
            route.abort()
        else:
            route.continue_()

    def observe(self, page):
        page.set_default_timeout(7000)
        page.on("pageerror", lambda e: self.errors.append(str(e)[:500]))
        page.on("console", lambda m: self.errors.append(m.text[:500]) if m.type == "error" and
                not m.text.startswith("Failed to load resource:") else None)

    def open(self, manage=True, url=None):
        page = self.context.new_page()
        page.goto(url or self.origin + ("/?token=" + self.token if manage else "/"))
        page.locator(".status-row a").wait_for()
        self.assertFalse(urlsplit(page.url).query)
        expect(page.locator(".access summary")).to_contain_text("Manage" if manage else "Read only")
        self.assertNotIn(self.token, page.content())
        return page

    def test_access(self):
        with self.serve():
            page = self.open()
            self.assertNotIn(self.token, page.evaluate("JSON.stringify(localStorage)"))
            self.open(False).close()
            page.locator(".access summary").click()
            page.get_by_label("Remember on this browser").check()
            expect(page.get_by_label("Remember on this browser")).to_be_checked()
            second = self.open(url=self.origin)
            second.locator(".access summary").click()
            second.get_by_text("Forget token").click()
            expect(page.locator(".access summary")).to_contain_text("Read only")
            self.assertNotIn(self.token, page.evaluate("JSON.stringify(localStorage)"))
            self.open(False).close()
            self.context.add_init_script("Object.defineProperty(window, 'localStorage', {get(){throw Error('unavailable')}})")
            self.open()

    def test_documents(self):
        self.cli("collection", "create", "A")
        self.cli("collection", "create", "B")
        folder = self.cwd / "folder"
        folder.mkdir()
        for i in range(52):
            (folder / f"{i:02}.md").write_text(f"# Note {i}\n\nA small note")
        note = folder / "last.md"
        note.write_text('# Last\n\n<img src="https://example.net/test" />\n\n' + "a" * 35000)
        self.cli("add", "A", folder)
        with self.serve():
            page = self.open()
            expect(page.locator(".record")).to_have_count(50)
            page.get_by_label("Next page").click()
            expect(page.locator(".record")).to_have_count(3)
            page.get_by_label("Filter by path").fill("last")
            expect(page.locator(".record")).to_have_count(1)
            expect(page.locator(".reader-title h2")).to_have_text("last.md")
            page.locator(".record").focus()
            page.keyboard.press("Enter")
            expect(page.locator(".prose")).to_contain_text("<img")
            expect(page.locator(".prose img")).to_have_count(0)
            self.assertNotIn("last", page.url)
            page.get_by_label("Plain text").click()
            expect(page.locator(".prose")).to_contain_text("# Last")
            note.write_text("replacement")
            self.cli("update", "A", note)
            page.get_by_text("Load more text").click()
            expect(page.locator(".reader .alert")).to_contain_text("revision changed")
            page.locator(".reader").get_by_text("Reload").click()
            expect(page.locator(".prose")).to_have_text("replacement")
            page.set_viewport_size({"width": 390, "height": 844})
            page.get_by_text("Back to documents").click()
            expect(page.locator(".record")).to_have_count(1)
            page.locator(".picker summary").click()
            page.get_by_label("Filter collections").fill("B")
            page.locator(".choices a").first.click()
            expect(page.locator(".picker summary")).to_contain_text("B")
            expect(page.locator(".record")).to_have_count(0)
            page.locator(".access summary").click()
            page.get_by_role("button", name="Dark").click()
            page.keyboard.press("Escape")
            expect(page.locator(".access summary")).to_be_focused()
            expect(page.locator("html")).to_have_attribute("data-theme", "Dark")
            expect(self.open(False).locator(".picker summary")).to_contain_text("B")


    def test_search(self):
        self.cli("collection", "create", "Library")
        note = self.cwd / "note.md"
        note.write_text("# Guides\n\n## Safety\n\nRead the owls bulletin.\n\n## Travel\n\nWalk to the bridge.")
        self.cli("add", "Library", note)
        hit = self.data("search", "Library", "owls")["results"][0]
        note.unlink()
        with self.serve():
            page = self.open(False)
            page.locator(".tab-row").get_by_text("Search").click()
            query = page.get_by_label("Query")
            query.fill("owls")
            query.press("Enter")
            page.get_by_text("View JSON").click()
            expect(page.locator(".result pre")).to_contain_text(hit["chunkId"])
            page.get_by_text("Show context").click()
            expect(page.locator(".neighbor").last).to_contain_text("bridge")
            page.get_by_text("Open document").click()
            expect(page.locator("mark")).to_have_text(hit["content"])
            self.assertNotIn("owls", page.url)
            self.assertNotIn("note.md", page.url)
            page.go_back()
            expect(query).to_have_value("owls")
            expect(page.locator(".neighbor").last).to_contain_text("bridge")
            query.fill("absent")
            query.press("Enter")
            expect(page.get_by_text("No matching passages")).to_be_visible()
            page.get_by_role("combobox", name="Mode").select_option("semantic")
            query.press("Enter")
            expect(page.locator(".alert")).to_contain_text("No embedding model")
            page.get_by_role("combobox", name="Mode").select_option("keyword")
            query.fill("owls")
            query.press("Enter")
            page.get_by_text("Open document").click()
            expect(page.locator("mark")).to_have_text(hit["content"])
            note.write_text("changed")
            self.cli("update", "Library", note)
            page.reload()
            expect(page.locator(".alert")).to_contain_text("passage is no longer available")


if __name__ == "__main__":
    unittest.main()
