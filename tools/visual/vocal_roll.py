"""Sample-clock vocal roll for offline karaoke video. Requires Pillow."""

from bisect import bisect_left, bisect_right
from dataclasses import dataclass
from enum import Enum

from PIL import Image, ImageDraw


class Phase(Enum):
    PAST = "#98738b"
    NOW = "#ffdf8b"
    FUTURE = "#f19bc0"


@dataclass(frozen=True)
class Note:
    start: int
    end: int
    midi: int

    def phase(self, now):
        if self.end <= now:
            return Phase.PAST
        return Phase.NOW if self.start <= now else Phase.FUTURE


@dataclass(frozen=True)
class View:
    width: int
    height: int
    cursor: int
    speed: int  # pixels per second
    rate: int = 48000
    background: str = "#08111b"
    grid: str = "#202637"

    def __post_init__(self):
        if self.height < 16 or not 0 < self.cursor < self.width - 1:
            raise ValueError("Invalid view geometry")
        if self.rate <= 0 or self.speed <= 0:
            raise ValueError("Provide a positive sample rate and scroll speed")

    def x(self, sample, now):
        # Only rasterise once, after subtracting timestamps. No beat or frame grid.
        return self.cursor + round((sample - now) * self.speed / self.rate)

    def canvas(self, now):
        image = Image.new("RGB", (self.width, self.height), self.background)
        draw = ImageDraw.Draw(image)
        start = self.x(now // self.rate * self.rate, now) % self.speed
        for x in range(start, self.width, self.speed):
            draw.line((x, 0, x, self.height - 1), self.grid)
        for y in (self.height // 3, 2 * self.height // 3):
            draw.line((0, y, self.width - 1, y), self.grid)
        draw.line((self.cursor, 0, self.cursor, self.height - 1), "#cfd7de", 2)
        return image


class VocalRoll:
    """One pitch layer. Gaps and chord holds are never pitched rectangles."""

    def __init__(self, view, notes):
        self.view = view
        self.notes = sorted(notes, key=lambda item: item.start)
        self.starts = [note.start for note in self.notes]
        self.ends = []
        latest = 0
        for note in self.notes:
            if note.start < 0 or note.end <= note.start or not 1 <= note.midi <= 127:
                raise ValueError("Expected a positive pitch and a nonempty sample interval")
            latest = max(note.end, latest)
            self.ends.append(latest)  # prefix maxima also handle overlapping notes
        self.low = min((n.midi for n in self.notes), default=60) - 1
        self.high = max((n.midi for n in self.notes), default=60) + 1
        self.half = min(4, max(2, view.height // 20))

    def visible(self, now):
        v = self.view
        if not self.notes or now < self.starts[0] or now >= self.ends[-1]:
            return
        # Scan the entire viewport even when the cursor is between two lyric lines.
        a = now - (v.cursor + 1) * v.rate // v.speed
        b = now + (v.width - v.cursor + 1) * v.rate // v.speed
        first = bisect_right(self.ends, a)
        last = bisect_left(self.starts, b)
        for note in self.notes[first:last]:
            x0 = v.x(note.start, now)
            x1 = v.x(note.end, now)
            if x1 <= 0 or x0 >= v.width:
                continue
            phase = note.phase(now)
            # Subpixel notes get one pixel. A note outside the current instant
            # must never mark the cursor as sung, even when an edge rounds to it.
            if phase is Phase.FUTURE:
                x0 = max(x0, v.cursor + 1)
            elif phase is Phase.PAST:
                x0 = min(x0, v.cursor - 1)
            x1 = max(x0 + 1, x1)
            if phase is Phase.NOW:
                x1 = max(x1, v.cursor + 1)
            pad = self.half + 2
            y = pad + round((self.high - note.midi) * (v.height - 1 - 2 * pad)
                            / (self.high - self.low))
            yield note, phase, max(0, x0), min(v.width, x1), y

    def render(self, now):
        image = self.view.canvas(now)
        draw = ImageDraw.Draw(image)
        # Draw the current pitch last, so off-beat overlaps cannot conceal it.
        for _, phase, x0, x1, y in sorted(self.visible(now), key=lambda r: r[1] is Phase.NOW):
            h = self.half + int(phase is Phase.NOW)
            box = (x0, y - h, x1 - 1, y + h)
            draw.rounded_rectangle(box, min(2, (x1 - x0) // 2), phase.value)
            if phase is Phase.NOW:
                draw.line((self.view.cursor, y - h, self.view.cursor, y + h), "#fff6d4")
        return image


class PitchTrace:
    """Colour a continuous measured pitch track without replacing it with notes."""

    def __init__(self, view, points, max_jump=10):
        self.view = view
        self.points = list(points)  # sample clock and lane y, None explicitly breaks a trace
        self.times = [s for s, _ in self.points]
        if self.times != sorted(self.times):
            raise ValueError("Pitch points must be in time order")
        self.max_jump = max_jump

    def render(self, now):
        v = self.view
        image = v.canvas(now)
        mask = Image.new("L", image.size)
        pen = ImageDraw.Draw(mask)
        left = now - v.cursor * v.rate // v.speed
        right = now + (v.width - v.cursor) * v.rate // v.speed
        a = max(0, bisect_left(self.times, left) - 1)
        b = bisect_right(self.times, right) + 1
        prev = None
        for sample, y in self.points[a:b]:
            curr = None if y is None else (v.x(sample, now), y)
            if prev and curr and abs(prev[1] - y) < self.max_jump:
                pen.line((prev, curr), 255, 4)
            prev = curr
        colors = Image.new("RGB", image.size, Phase.FUTURE.value)
        pen = ImageDraw.Draw(colors)
        pen.rectangle((0, 0, v.cursor - 1, v.height), Phase.PAST.value)
        if mask.crop((v.cursor, 0, v.cursor + 1, v.height)).getbbox():
            pen.rectangle((v.cursor - 5, 0, v.cursor + 5, v.height), Phase.NOW.value)
        image.paste(colors, mask=mask)
        return image
