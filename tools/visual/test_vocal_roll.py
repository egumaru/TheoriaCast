"""Run with python -m unittest discover -s tools/visual."""

import unittest

from vocal_roll import Note, Phase, PitchTrace, View, VocalRoll


class RollTest(unittest.TestCase):
    view = View(800, 56, 200, 180)

    def test_only_pitched_notes(self):
        for midi in (0, 128):
            with self.assertRaises(ValueError):
                VocalRoll(self.view, [Note(1, 100, midi)])
        with self.assertRaises(ValueError):
            VocalRoll(self.view, [Note(4, 4, 60)])
        self.assertEqual(VocalRoll(self.view, []).render(0).tobytes(),
                         self.view.canvas(0).tobytes())

    def test_timing_is_relative_to_sample_not_beat(self):
        note = Note(1997, 15113, 62)
        roll = VocalRoll(self.view, [note, Note(17600, 31020, 66)])
        for now in (2000, 3200, 3600, 4800, 6000):
            _, phase, left, right, _ = next(roll.visible(now))
            self.assertEqual(Phase.NOW, phase)
            for sample, pixel in [(note.start, left), (note.end, right)]:
                self.assertLessEqual(abs((sample - now) * 180 / 48000 - (pixel - 200)), 0.5)
        self.assertEqual(Phase.PAST, note.phase(note.end))
        self.assertEqual(Phase.NOW, note.phase(note.start))

    def test_lookahead_survives_rest_but_not_intro_or_ending(self):
        roll = VocalRoll(self.view, [Note(600, 2400, 61), Note(4400, 8600, 63)])
        for now in (0, 599, 8600, 9200):
            self.assertFalse(list(roll.visible(now)))
        for now in (2400, 3300, 4399):
            windows = list(roll.visible(now))
            self.assertEqual([p[1] for p in windows], [Phase.PAST, Phase.FUTURE])
            self.assertTrue(all(not a <= 200 < b for _, _, a, b, _ in windows))
            actual = roll.render(now)
            self.assertFalse(any(actual.getpixel((200, y)) == (255, 246, 212)
                                 for y in range(56)))

    def test_pixel_colors_and_no_second_strip(self):
        roll = VocalRoll(self.view, [Note(0, 9000, 60), Note(9100, 18000, 62),
                                     Note(19000, 30000, 64)])
        image = roll.render(12000)
        colors = {rgb for _, rgb in image.getcolors()}
        self.assertTrue({(152, 115, 139), (255, 223, 139), (241, 155, 192)} <= colors)
        for _, _, a, b, y in roll.visible(12000):
            x = (a + b) // 2
            self.assertLessEqual(max(abs(row - y) for row in range(56)
                                     if image.getpixel((x, row))[0] > 90), 3)

    def test_one_sample_and_overlap(self):
        roll = VocalRoll(self.view, [Note(0, 18001, 60), Note(4800, 4801, 68)])
        active = list(roll.visible(4800))
        self.assertEqual(len(active), 2)
        self.assertEqual(active[1][2:4], (200, 201))
        self.assertEqual(len(list(roll.visible(15000))), 2)

    def test_measured_trace_gap(self):
        trace = PitchTrace(self.view, [(0, 12), (2400, 14), (3600, None),
                                       (6000, 13), (9000, 12)])
        image = trace.render(4200)
        self.assertNotIn((255, 223, 139), {c for _, c in image.getcolors()})
        image = trace.render(1200)
        self.assertIn((255, 223, 139), {c for _, c in image.getcolors()})


if __name__ == "__main__":
    unittest.main()
