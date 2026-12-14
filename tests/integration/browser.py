"""Optional browser checks. Run against a published host with Playwright Chromium or Firefox."""
import os
from pathlib import Path
from urllib.parse import urlsplit
import unittest

from playwright.sync_api import sync_playwright, expect

from web import Web


class BrowserCase(Web):
    @classmethod
    def setUpClass(cls):
        cls.engine = os.environ.get("RECALL_TEST_BROWSER", "chromium")
        if cls.engine not in ("chromium", "firefox"):
            raise ValueError("Use chromium or firefox for RECALL_TEST_BROWSER")
        cls.playwright = sync_playwright().start()
        cls.addClassCleanup(cls.playwright.stop)
        cls.browser = getattr(cls.playwright, cls.engine).launch()

    @classmethod
    def tearDownClass(cls):
        cls.browser.close()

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
            if route.request.headers.get("referer") not in (None, self.origin + "/"):
                self.errors.append("Unexpected path or query in a referrer")
            if "authorization" in route.request.headers:
                write = route.request.method in ("POST", "DELETE") and not url.path.endswith("/search")
                if url.path != "/api/access" and not write:
                    self.errors.append("Unexpected credential on a read or asset request")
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


class Browser(BrowserCase):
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
            temporary = self.open()
            temporary.locator(".access summary").click()
            remember = temporary.get_by_label("Remember on this browser")
            remember.click()
            expect(temporary.locator(".access [role=alert]")).to_contain_text("Browser storage is unavailable")
            expect(remember).not_to_be_checked()
            expect(temporary.locator(".access summary")).to_contain_text("Manage")

    def test_documents(self):
        self.cli("collection", "create", "A")
        self.cli("collection", "create", "B")
        folder = self.cwd / "folder"
        folder.mkdir()
        for i in range(52):
            (folder / f"{i:02}.md").write_text(f"# Note {i}\n\nA small note")
        note = folder / "last.md"
        example = "```sh\n# literal\n```\n~~~"
        note.write_text('# Last\n\n<img src="https://example.net/test" />\n\n'
                        f"````markdown\n{example}\n````\n\n- First note\n- Last note\n\n" + "a" * 35000)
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
            expect(page.locator(".prose pre")).to_have_text(example)
            expect(page.locator(".prose li")).to_have_text(["First note", "Last note"])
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
            if self.engine == "chromium":
                self.context.grant_permissions(["clipboard-read", "clipboard-write"], origin=self.origin)
                page.get_by_text("Copy citation").click()
                expect(page.locator(".toasts")).to_contain_text("Citation copied")
                self.assertIn(hit["chunkId"], page.evaluate("navigator.clipboard.readText()"))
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
            expect(page.locator(".result pre")).to_contain_text(hit["chunkId"])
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

    def confirm(self, page, action, value=None):
        dialog = page.locator(".prompt-content")
        if value is not None:
            dialog.locator("input").first.fill(str(value))
        dialog.get_by_role("button", name=action, exact=True).click()
        expect(dialog).to_have_count(0)

    def test_writes(self):
        import json
        from cli import BIN
        from mcp import Server
        note = self.cwd / "test.txt"
        note.write_text("Only the stored version")
        with self.serve():
            page = self.open()
            page.get_by_text("Create collection", exact=True).first.click()
            self.confirm(page, "Create collection", "Reports")
            expect(page.locator(".picker summary")).to_contain_text("Reports")
            page.get_by_text("Add file", exact=True).click()
            self.confirm(page, "Add file", note)
            expect(page.locator(".prose")).to_have_text("Only the stored version")
            note.write_text("Revised")
            page.get_by_text("Update from file", exact=True).click()
            self.confirm(page, "Update from file", note)
            expect(page.locator(".prose")).to_have_text("Revised")
            page.get_by_label("Remove document", exact=True).click()
            expect(page.get_by_role("button", name="Cancel")).to_be_focused()
            page.keyboard.press("Escape")
            expect(page.get_by_label("Remove document", exact=True)).to_be_focused()
            page.get_by_label("Remove document", exact=True).click()
            self.confirm(page, "Remove document")
            expect(page.get_by_text("No stored documents")).to_be_visible()
            self.assertEqual(note.read_text(), "Revised")
            page.locator(".picker summary").click()
            page.get_by_text("New collection", exact=True).click()
            self.confirm(page, "Create collection", "Notes")
            expect(page.locator(".picker summary")).to_contain_text("Notes")
            page.locator(".tab-row").get_by_text("Collection", exact=True).click()
            config = page.locator(".config pre")
            expect(config).to_contain_text("Notes")
            page.locator(".metadata summary").click()
            page.get_by_label("Reports").check()
            expect(config).to_contain_text("Reports")
            runner = json.loads(config.inner_text())["mcpServers"]["recall"]
            self.assertEqual(runner["command"], str(BIN))
            self.assertEqual(runner["env"]["RECALL_HOME"], str(self.home))
            self.assertEqual(runner["args"][0], "mcp")
            server = Server(self, *runner["args"][1:])
            self.assertEqual(["Notes", "Reports"], [c["name"] for c in server.call("list_collections")])
            server.close()
            page.get_by_label("All collections at MCP startup").check()
            expect(config).to_contain_text("--all")
            page.get_by_text("Remove", exact=True).click()
            dialog = page.locator(".prompt-content")
            dialog.locator("input").fill("wrong")
            expect(dialog.get_by_role("button", name="Remove collection")).to_be_disabled()
            self.confirm(page, "Remove collection", "Notes")
            expect(page.locator(".picker summary")).to_contain_text("Reports")
            expect(page.locator(".alert")).to_have_count(0)

    def test_reconnect(self):
        folder = self.cwd / "reference"
        folder.mkdir()
        for n in range(2):
            (folder / f"{n}.txt").write_text("evergreen")
        self.cli("collection", "create", "Library")
        with self.serve():
            page = self.open()
            writes = []
            page.on("request", lambda r: writes.append(r.method) if r.method == "POST" else None)
            page.route("**/api/operations/*", lambda route: route.abort(), times=1)
            page.get_by_text("Add folder", exact=True).click()
            self.confirm(page, "Add folder", folder)
            expect(page.locator(".alert")).to_contain_text("Server unavailable")
            # Even a successful read on another page must leave a way to resume polling.
            page.locator(".models-link").click()
            expect(page.get_by_text("Install from folder")).to_be_visible()
            expect(page.get_by_label("Operation status")).to_be_visible()
            page.get_by_text("Reconnect").click()
            expect(page.locator(".operation")).to_contain_text("2 added")
            self.assertEqual(writes, ["POST"])
            page.locator(".tab-row").get_by_text("Documents").click()
            expect(page.locator(".record")).to_have_count(2)

    def test_sync(self):
        folder = self.cwd / "reference"
        folder.mkdir()
        for n in range(3):
            (folder / f"{n}.txt").write_text("evergreen")
        self.cli("collection", "create", "Library")
        self.cli("add", "Library", folder)
        (folder / "0.txt").unlink()
        (folder / "2.txt").write_text("updated")
        with self.serve():
            read = self.open(False)
            read.locator(".tab-row").get_by_text("Sync", exact=True).click()
            expect(read.get_by_text("Management access required")).to_be_visible()
            expect(read.locator(".sync-form")).to_have_count(0)
            expect(read.get_by_text("Apply sync", exact=True)).to_have_count(0)
            page = self.open()
            page.get_by_role("link", name="Preview sync", exact=True).click()
            page.get_by_label("Absolute folder path").fill(str(folder))
            page.get_by_role("button", name="Preview", exact=True).click()
            expect(page.locator(".path-row.missing")).to_have_count(1)
            expect(page.locator(".review .metadata .path-row")).to_have_count(0)
            page.get_by_text("Unchanged files").click()
            expect(page.locator(".review .metadata .path-row")).to_contain_text("1.txt")
            expect(page.locator(".path-row.updated")).to_have_count(1)
            page.get_by_label("Remove missing files").check()
            expect(page.locator(".path-row.removed")).to_have_count(1)
            page.get_by_text("Apply sync", exact=True).click()
            expect(page.locator(".prompt-content")).to_contain_text("0.txt")
            expect(page.get_by_text("Cancel", exact=True)).to_be_focused()
            (folder / "1.txt").unlink()
            page.get_by_text("Apply and remove", exact=True).click()
            expect(page.locator(".prompt-content .alert")).to_contain_text("changed since")
            page.get_by_text("Cancel", exact=True).click()
            self.assertEqual(len(self.data("list", "Library")), 3)
            page.get_by_role("button", name="Preview", exact=True).click()
            expect(page.locator(".path-row.removed")).to_have_count(2)
            page.get_by_text("Apply sync", exact=True).click()
            self.confirm(page, "Apply and remove")
            expect(page.locator(".operation")).to_contain_text("2 removed")
            expect(page.get_by_label("Absolute folder path")).to_have_value("")
            doc, = self.data("list", "Library")
            self.assertEqual(doc["revision"], 2)

    def test_sync_named_source(self):
        folder = self.cwd / "original"
        folder.mkdir()
        (folder / "guide.txt").write_text("Reference text")
        self.cli("collection", "create", "Library")
        self.cli("add", "Library", folder, "--source", "first")
        with self.serve():
            page = self.open()
            page.get_by_label("Add file or folder").click()
            page.get_by_role("button", name="Add folder", exact=True).click()
            page.locator(".prompt-content input").last.fill("second")
            self.confirm(page, "Add folder", folder)
            expect(page.locator(".record")).to_have_count(2)
            moved = folder.rename(self.cwd / "relocated")
            (moved / "guide.txt").write_text("Updated reference")
            page.get_by_role("link", name="Preview sync", exact=True).click()
            source = page.get_by_label("Folder source")
            path = page.get_by_label("Absolute folder path")
            preview = page.get_by_role("button", name="Preview", exact=True)
            apply = page.get_by_role("button", name="Apply sync", exact=True)
            expect(preview).to_be_disabled()
            source.select_option("first")
            path.fill(str(moved))
            preview.click()
            expect(page.locator(".path-row.updated")).to_have_count(1)
            source.select_option("second")
            expect(path).to_have_value("")
            expect(apply).to_be_disabled()
            path.fill(str(moved))
            preview.click()
            expect(page.locator(".review")).to_contain_text("second")
            apply.click()
            self.confirm(page, "Apply sync")
            expect(page.locator(".operation")).to_contain_text("1 updated")
            revisions = {d["sourceName"]: d["revision"] for d in self.data("list", "Library")}
            self.assertEqual({"first": 1, "second": 2}, revisions)

    def test_model_catalog(self):
        with self.serve():
            page = self.open()
            page.get_by_text("Explore models").click()
            expect(page.get_by_text("No models installed")).to_be_visible()
            page.get_by_role("button", name="Download", exact=True).first.click()
            expect(page.locator(".prompt-content")).to_contain_text("Hugging Face")
            page.get_by_text("Cancel", exact=True).click()
            self.assertEqual([], self.api("/models")["packages"])
            page.get_by_text("Back to workspace").click()
            expect(page.get_by_text("Create your first collection")).to_be_visible()

    @unittest.skipUnless(os.getenv("RECALL_TEST_MODELS"), "requires local model fixtures")
    def test_model_activation(self):
        from models import MODEL, INT8
        self.cli("collection", "create", "Library")
        note = self.cwd / "guide.txt"
        passage = "Sessions expire after 30 minutes of inactivity. Sign in again to resume your work."
        note.write_text(passage)
        self.cli("add", "Library", note)
        note.unlink()
        with self.serve():
            page = self.open()
            page.locator(".models-link").click()
            page.get_by_text("Install from folder").click()
            self.confirm(page, "Install", Path(os.environ["RECALL_TEST_MODELS"]) / MODEL / "int8-v1")
            expect(page.get_by_text(INT8, exact=True)).to_be_visible(timeout=30000)
            page.get_by_text("Package details").click()
            expect(page.get_by_text("Fingerprint")).to_be_visible()
            page.get_by_text("Activate", exact=True).click()
            self.confirm(page, "Activate")
            expect(page.get_by_text("Hybrid search available")).to_be_visible(timeout=30000)
            expect(page.get_by_role("button", name="Remove", exact=True)).to_have_count(0)
            page.locator(".tab-row").get_by_text("Search", exact=True).click()
            page.get_by_role("combobox", name="Mode").select_option("semantic")
            query = page.get_by_label("Query")
            query.fill("When will I be logged out if I leave my computer?")
            query.press("Enter")
            page.get_by_text("Open document").click(timeout=30000)
            expect(page.locator("mark")).to_have_text(passage)

    def test_navigation_and_accessibility(self):
        self.cli("collection", "create", "Library")
        folder = self.cwd / "books"
        folder.mkdir()
        for n in range(160):
            (folder / f"{n:03}.md").write_text(f"# Guide {n}\n\nA useful reference about sparrows.")
        self.cli("add", "Library", folder)
        with self.serve():
            page = self.open()
            page.emulate_media(reduced_motion="reduce", forced_colors="active")
            page.set_viewport_size({"width": 320, "height": 640})
            self.assertTrue(page.evaluate("matchMedia('(forced-colors: active)').matches"))
            self.assertEqual("0s", page.locator(".record").first.evaluate("e => getComputedStyle(e).transitionDuration"))
            page.locator(".skip").focus()
            page.keyboard.press("Enter")
            expect(page.locator("main")).to_be_focused()
            expect(page.locator(".record")).to_have_count(50)
            more = page.get_by_label("More document actions")
            more.focus()
            page.keyboard.press("Enter")
            expect(page.get_by_role("link", name="Preview sync")).to_be_visible()
            page.keyboard.press("Escape")
            expect(more).to_be_focused()
            self.assertEqual(0, page.evaluate("document.documentElement.scrollWidth - innerWidth"))
            record = page.locator(".record").nth(32)
            record.focus()
            old = page.locator(".records").evaluate("e=>e.scrollTop")
            self.assertGreater(old, 0)
            page.keyboard.press("Enter")
            expect(page.locator(".back-link")).to_be_focused()
            expect(page.locator(".reader-title h2")).to_have_text("032.md")
            page.get_by_role("button", name="Remove document", exact=True).click()
            dialog = page.get_by_role("dialog", name="Remove document?")
            expect(dialog).to_be_visible()
            expect(page.get_by_role("button", name="Cancel")).to_be_focused()
            page.keyboard.press("Escape")
            expect(page.get_by_role("button", name="Remove document", exact=True)).to_be_focused()
            page.go_back()
            expect(record).to_be_focused()
            self.assertEqual(old, page.locator(".records").evaluate("e=>e.scrollTop"))

            # 1280 x 800 display at 200% scale. Reflow across both sides of the desktop breakpoint.
            session = self.context.new_cdp_session(page) if self.engine == "chromium" else None
            if session:
                session.send("Emulation.setDeviceMetricsOverride", dict(width=640, height=400, deviceScaleFactor=2, mobile=False))
                self.assertEqual(2, page.evaluate("devicePixelRatio"))
            else:
                page.set_viewport_size({"width": 640, "height": 400})
            self.assertEqual(0, page.evaluate("document.documentElement.scrollWidth - innerWidth"))
            page.locator(".compact-tabs summary").click()
            page.get_by_role("navigation").get_by_role("link", name="Search").click()
            query = page.get_by_label("Query")
            query.fill("sparrows")
            query.press("Enter")
            expect(page.locator(".result-info")).to_contain_text("10 passages")
            if session:
                tree = session.send("Accessibility.getFullAXTree")
                self.assertTrue(any(n["role"]["value"] == "status" and
                                    any(p["name"] == "live" and p["value"]["value"] == "polite" for p in n.get("properties", ()))
                                    for n in tree["nodes"]))
            page.get_by_label("Limit", exact=True).fill("1000")
            query.press("Enter")
            expect(page.locator(".result-info")).to_contain_text("160 passages")
            expect(page.locator(".result")).to_have_count(25)
            page.get_by_label("Next results").first.click()
            expect(page.locator(".rank").first).to_have_text("26")
            page.get_by_label("Results page").first.select_option("150")
            expect(page.locator(".result")).to_have_count(10)
            expect(page.locator(".rank").first).to_have_text("151")
            if session:
                session.send("Emulation.clearDeviceMetricsOverride")
            page.set_viewport_size({"width": 959, "height": 700})
            page.locator(".result .inline-link").first.click()
            expect(page.locator(".catalogue")).not_to_be_visible()
            page.set_viewport_size({"width": 960, "height": 700})
            expect(page.locator(".catalogue")).to_be_visible()
            expect(page.locator("mark")).to_contain_text("sparrows")
            page.go_back()
            expect(page.locator(".rank").first).to_have_text("151")
            expect(page.get_by_label("Results page").first).to_have_value("150")
            self.assertEqual(0, page.evaluate("document.documentElement.scrollWidth - innerWidth"))

    def test_changed_workspace(self):
        self.cli("collection", "create", "Library")
        folder = self.cwd / "books"
        folder.mkdir()
        for i in [1, 2]:
            (folder / f"{i}.txt").write_text(f"Adventure {i}")
        self.cli("add", "Library", folder)
        with self.serve():
            page = self.open()
            page.locator(".record").first.click()
            expect(page.locator(".prose")).to_have_text("Adventure 1")
            self.cli("remove", "Library", self.data("list", "Library")[0]["documentId"])
            page.get_by_role("button", name="Refresh from storage").click()
            page.get_by_role("button", name="Refresh documents").click()
            expect(page.locator(".prose")).to_have_text("Adventure 2")
            (self.home / "indexes").rename(self.cwd / "offline")
            page.locator(".tab-row").get_by_text("Collection", exact=True).click()
            page.get_by_label("Refresh collection", exact=True).click()
            expect(page.locator(".status-row")).to_contain_text("Index missing")
            page.get_by_role("button", name="Rebuild index").click()
            self.confirm(page, "Rebuild index")
            expect(page.locator(".status-row")).to_contain_text("Index ready")
            self.assertTrue(self.data("search", "Library", "Adventure")["results"])
            self.cli("collection", "remove", "Library", "--yes")
            self.cli("collection", "create", "Library")
            page.get_by_label("Refresh collection", exact=True).click()
            expect(page.get_by_text("No stored documents")).to_be_visible()
            expect(page.get_by_role("alert")).to_contain_text("no longer exists")

    def test_rotated_workspace(self):
        with self.serve():
            page = self.open()
            original_port = self.port
            page.locator(".access summary").click()
            page.get_by_label("Remember on this browser").check()
            expect(page.get_by_label("Remember on this browser")).to_be_checked()
            page.keyboard.press("Escape")
            page.get_by_text("Create collection", exact=True).first.click()
            page.locator(".prompt-content input").fill("Never replay")
        with self.serve("--rotate-token", port=original_port):
            page.locator(".prompt-content").get_by_role("button", name="Create collection").click()
            expect(page.locator(".access summary")).to_contain_text("Read only")
            self.assertFalse(self.api("/collections")["collections"])
            self.open(False).close()
            self.open().close()
        with self.serve():
            self.open(False).close()
            self.open().close()

    def test_profile(self):
        with self.serve():
            scope, result = self.profile()
            page = self.open(False, self.origin + scope + "/search")
            query = page.get_by_label("Query")
            expect(query).to_be_visible()
            # Count encoded response bodies separately from HTTP headers and user data.
            entry, assets = page.evaluate("""() => [
                performance.getEntriesByType('navigation')[0].encodedBodySize,
                performance.getEntriesByType('resource')
                    .filter(r => !new URL(r.name).pathname.startsWith('/api/'))
                    .reduce((total, r) => total + r.encodedBodySize, 0)]""")
            self.assertGreater(entry, 0)
            self.assertGreater(assets, 0)
            print(f"{self.browser.version} {result['mode']} profile, {entry} entry + {assets} asset bytes", flush=True)
            query.fill("sessions")
            query.press("Enter")
            expect(page.locator(".result-info .badge")).to_have_text(result["mode"].title())
            page.get_by_text("Open document").first.click()
            expect(page.locator("mark")).to_have_text(result["results"][0]["content"])
            page.reload()
            expect(page.locator("mark")).to_have_text(result["results"][0]["content"])

    def test_last_page(self):
        self.cli("collection", "create", "Guides")
        folder = self.cwd / "source"
        folder.mkdir()
        for i in range(51):
            (folder / f"{i:02}.txt").write_text(f"Guide {i}")
        self.cli("add", "Guides", folder)
        with self.serve():
            page = self.open()
            page.get_by_label("Next page").click()
            expect(page.locator(".prose")).to_have_text("Guide 50")
            page.get_by_role("button", name="Remove document", exact=True).click()
            self.confirm(page, "Remove document")
            expect(page.locator(".prose")).to_have_text("Guide 49")
            expect(page.locator(".record[aria-current]")).to_be_in_viewport()
            self.assertTrue((folder / "50.txt").exists())
            page.locator(".tab-row").get_by_text("Collection", exact=True).click()
            page.get_by_text("Remove", exact=True).click()
            self.confirm(page, "Remove collection", "Guides")
            expect(page.get_by_text("Create your first collection")).to_be_visible()
            self.assertFalse(self.data("collection", "list"))

    def test_slow_search(self):
        old = self.data("collection", "create", "A")["id"]
        self.cli("collection", "create", "B")
        path = self.cwd / "one.txt"
        for collection in ("A", "B"):
            path.write_text(f"Winter in collection {collection}")
            self.cli("add", collection, path)
        with self.serve():
            page = self.open()
            held = []
            page.route(f"**/api/collections/{old}/search", lambda route: held.append(route))
            page.locator(".tab-row").get_by_text("Search").click()
            page.get_by_label("Query").fill("winter")
            with page.expect_request(f"**/api/collections/{old}/search"):
                page.get_by_label("Query").press("Enter")
            expect(page.get_by_text("Searching stored passages…")).to_be_visible()
            page.locator(".picker summary").click()
            page.locator(".choices a").last.click()
            expect(page.locator(".prose")).to_have_text("Winter in collection B")
            page.locator(".tab-row").get_by_text("Search").click()
            expect(page.get_by_label("Query")).to_have_value("")
            page.get_by_label("Query").fill("winter")
            page.get_by_label("Query").press("Enter")
            expect(page.locator(".excerpt")).to_have_text("Winter in collection B")
            with page.expect_response(f"**/api/collections/{old}/search"):
                held[0].continue_()
            page.locator(".tab-row").get_by_text("Documents").click()
            page.locator(".tab-row").get_by_text("Search").click()
            expect(page.locator(".excerpt")).to_have_text("Winter in collection B")


if __name__ == "__main__":
    unittest.main()
