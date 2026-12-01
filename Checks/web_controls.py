"""Browser acceptance for the viewer controls. Run against Source or a local test host."""
import argparse
from pathlib import Path

from playwright.sync_api import expect, sync_playwright


def verify(base, output, executable):
    with sync_playwright() as browser_api:
        browser = browser_api.chromium.launch(executable_path=executable)
        context = browser.new_context(viewport={"width": 960, "height": 840})
        page = context.new_page()
        errors = []
        page.on("pageerror", lambda error: errors.append(str(error)))
        page.goto(base, wait_until="domcontentloaded")
        toolbar = page.get_by_role("group", name="Show resources")
        expect(toolbar.get_by_role("button", name="CPU", exact=True)).to_have_attribute("aria-pressed", "true")
        toolbar.get_by_role("button", name="Disk", exact=True).click()
        disk = page.get_by_role("region", name="Disk", exact=True)
        cpu = page.get_by_role("region", name="CPU", exact=True)
        face = disk.locator(".resource-overview > .resource-card-face")
        expect(face.get_by_role("button", name="Hide graph")).to_be_visible(timeout=30000)
        expect(face.get_by_role("button", name="Latest capture")).to_have_attribute("aria-pressed", "false")
        expect(face.locator(".resource-plot svg")).to_be_visible(timeout=35000)
        for pane in (cpu, disk):
            assert pane.evaluate("""pane => [pane, ...pane.querySelectorAll(
                '.resource-overview, .resource-card-face, .resource-chart, .resource-dock')]
                .every(e => e.clientWidth + 2 >= e.scrollWidth)"""), "The pane has horizontal overflow"
        page.screenshot(path=str(output / "after-half-screen.png"))

        expanded = face.bounding_box()["height"]
        face.get_by_role("button", name="Latest capture").click()
        expect(face.get_by_role("table", name="Captured disk I/O by workload in MiB per second")).to_be_visible()
        expect(face.locator(".resource-plot")).to_be_visible()
        assert face.evaluate("e => e.clientWidth + 2 >= e.scrollWidth"), "Latest capture widens the pane"
        face.get_by_role("button", name="Latest capture").click()
        face.get_by_role("button", name="Hide graph").click()
        face.get_by_role("button", name="Hide metrics").click()
        expect(face.locator(".resource-chart")).to_have_count(0)
        assert face.bounding_box()["height"] < expanded, "Hidden overview content leaves blank space"
        face.get_by_role("button", name="Show graph").click()
        face.get_by_role("button", name="Show metrics").click()

        order = face.get_by_role("button", name="Cycle card sort order")
        for label in ("Busiest descendant", "Name", "Highest card activity"):
            order.click()
            expect(order).to_have_attribute("title", f"Card order: {label}. Switch to " + {
                "Busiest descendant": "name.", "Name": "highest card activity.",
                "Highest card activity": "busiest descendant.",
            }[label])
        settings = page.get_by_role("button", name="View settings")
        settings.click()
        page.get_by_label("Disk card activity").select_option("WriteIo")
        settings.click()

        card = disk.locator(".resource-card:not(.resource-overview)").first
        expect(card).to_be_visible()
        card.locator(":scope > .resource-card-face .resource-name").click()
        override = card.locator(":scope > .resource-card-face select.card-metric-picker")
        expect(override).to_be_visible()
        override.select_option("ReadIo")
        expect(override).to_have_value("ReadIo")

        table = disk.get_by_role("table", name="Path rankings")
        expect(table).to_be_visible(timeout=30000)
        grip = table.get_by_role("button", name="Resize Process", exact=True)
        initial = grip.locator("..").bounding_box()["width"]
        grip.focus()
        grip.press("ArrowRight")
        bounds = grip.bounding_box()
        x, y = bounds["x"] + bounds["width"] / 2, bounds["y"] + bounds["height"] / 2
        page.mouse.move(x, y)
        page.mouse.down()
        page.mouse.move(x + 40, y, steps=4)
        page.mouse.up()
        changed = grip.locator("..").bounding_box()["width"]
        assert changed > initial + 15, "Resizing did not change the column"
        menu = disk.locator(".ranking-columns-bar summary").last
        menu.click()
        disk.get_by_role("checkbox", name="Folder", exact=True).uncheck()
        expect(table.get_by_role("columnheader", name="Folder", exact=True)).to_have_count(0)
        menu.click()
        page.screenshot(path=str(output / "after-columns.png"))
        page.reload(wait_until="domcontentloaded")
        expect(table).to_be_visible(timeout=30000)
        expect(table.get_by_role("columnheader", name="Folder", exact=True)).to_have_count(0)
        assert abs(grip.locator("..").bounding_box()["width"] - changed) < 3, "Width did not persist"
        menu.click()
        disk.get_by_role("button", name="Reset columns").click()
        expect(table.locator("th[data-column='text-2']")).to_be_visible()
        menu.click()

        toolbar.get_by_role("button", name="Validation").click()
        providers = page.get_by_role("group", name="Validation providers")
        for group in ("Task Manager", "Resource Monitor", "ClickStack"):
            expect(providers.get_by_role("group", name=group, exact=True)).to_be_visible()
        expect(page.locator(".validation-pane")).to_have_count(0)
        task = providers.get_by_role("button", name="Task Manager - Details")
        task.click()
        expect(page.locator(".validation-pane")).to_have_count(1)
        expect(page.get_by_role("button", name="Close Task Manager - Details")).to_be_visible()
        clickstack = providers.get_by_role("button", name="ClickStack - Host CPU")
        clickstack.click()
        expect(page.locator(".validation-pane")).to_have_count(2)
        expect(page.locator(".validation-pane").nth(1).locator("[role=status]").first).to_be_visible(timeout=18000)
        page.screenshot(path=str(output / "after-validation.png"))
        clickstack.click()
        task.click()
        expect(page.locator(".validation-pane")).to_have_count(0)
        assert not errors, errors
        print("Passed split-screen overflow, capture visibility, card order, column persistence, and validation toggles.")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("base")
    cli.add_argument("--output", type=Path, required=True)
    cli.add_argument("--executable")
    args = cli.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    verify(args.base, args.output, args.executable)
