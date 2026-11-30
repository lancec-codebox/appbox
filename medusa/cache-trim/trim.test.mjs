import { test } from "node:test";
import assert from "node:assert/strict";
import { itemsOf, plan } from "./trim.js";

const H = 3600e3, NOW = 1000 * 24 * H;
const o = (key, size, ageH) => ({ key, size, uploaded: NOW - ageH * H });

test("an item is everything under cache/<id>/, timed by its newest file; _log is ignored", () => {
  const items = itemsOf([o("cache/a/video.mp4", 10, 50), o("cache/a/subs/en.vtt", 1, 40), o("cache/b/video.mp4", 5, 30), o("_log/x.json", 1, 1), o("loose.bin", 2, 60)]);
  assert.deepEqual(items.map(i => [i.id, i.size, i.keys.length]).sort(), [["cache/a/", 11, 2], ["cache/b/", 5, 1], ["loose.bin", 2, 1]]);
  assert.equal(items.find(i => i.id === "cache/a/").uploaded, NOW - 40 * H);
});

test("under the limit: nothing is deleted", () => {
  const p = plan([o("cache/a/video.mp4", 40, 100), o("cache/b/video.mp4", 50, 100)], 100, 24 * H, NOW);
  assert.equal(p.deleteKeys.length, 0); assert.equal(p.total, 90);
});

test("over the limit: whole items, oldest first, until at or under it", () => {
  const p = plan([o("cache/a/video.mp4", 60, 300), o("cache/a/subs/en.vtt", 1, 300), o("cache/b/video.mp4", 50, 200), o("cache/c/video.mp4", 40, 100)], 100, 24 * H, NOW);
  assert.deepEqual(p.deleteKeys, ["cache/a/video.mp4", "cache/a/subs/en.vtt"]); assert.equal(p.after, 90); assert.equal(p.deleteItems, 1);
});

test("an item younger than the minimum age is never deleted, even over the limit", () => {
  const p = plan([o("cache/a/video.mp4", 80, 30), o("cache/b/video.mp4", 80, 5)], 100, 24 * H, NOW);
  assert.deepEqual(p.deleteKeys, ["cache/a/video.mp4"]); assert.equal(p.after, 80);
  const q = plan([o("cache/a/video.mp4", 200, 5)], 100, 24 * H, NOW);
  assert.equal(q.deleteKeys.length, 0); assert.equal(q.blockedByAge, true);
});
