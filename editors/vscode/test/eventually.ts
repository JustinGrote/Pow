import { strict as assert } from "node:assert";
import { setTimeout as delay } from "node:timers/promises";

export async function eventually(check: () => boolean | Promise<boolean>, message: string): Promise<void> {
  const end = performance.now() + 5000;
  while (performance.now() < end) {
    if (await check()) {
      return;
    }
    await delay(50);
  }
  assert.fail(message);
}
