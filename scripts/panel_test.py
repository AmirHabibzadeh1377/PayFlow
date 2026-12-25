import os
"""Optional browser regression for the local Compose sandbox, using Playwright with Chrome."""
import subprocess
from pathlib import Path
from playwright.sync_api import sync_playwright, expect

root = Path(__file__).resolve().parents[1]
token = subprocess.check_output(
    ["docker", "compose", "exec", "-T", "api", "dotnet", "PayFlow.Api.dll", "token", "shop1", "demo"],
    cwd=root, text=True
).strip()
errors = []
with sync_playwright() as pw:
    browser = pw.chromium.launch(channel="chrome", headless=True)
    page = browser.new_page(viewport={"width": 1360, "height": 850})
    page.on("pageerror", lambda error: errors.append(error.name))
    page.goto("http://127.0.0.1:" + os.getenv("PAYFLOW_PORT","5180") + "/")
    page.locator("#credential").fill(token)
    page.get_by_role("button", name="Connect", exact=True).click()
    expect(page.locator("#data")).to_contain_text("AED")
    expect(page.locator("#live")).to_have_text("Live", timeout=15000)
    folder = root / ".local" / "screens"
    folder.mkdir(parents=True, exist_ok=True)
    page.screenshot(path=folder / "overview.png")
    page.get_by_role("button", name="Payments", exact=True).click()
    page.locator("#data button").first.click()
    expect(page.locator("#data")).to_contain_text("PaymentRequested")
    page.get_by_role("button", name="Finance", exact=True).click()
    expect(page.locator("#data")).to_contain_text("Finalized")
    page.get_by_role("button", name="Operations", exact=True).click()
    expect(page.locator("#data")).to_contain_text("shop1-atlas")
    assert not errors, errors
    browser.close()
    print("Dashboard and live connection passed")
