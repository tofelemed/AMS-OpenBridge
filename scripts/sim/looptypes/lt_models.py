"""Loop-types lab test plant: the building blocks (LAB ONLY).

Everything works in % of span (0-100) so one set of blocks serves flow, temperature, pressure and level; a Loop converts
to engineering units only when it publishes.

  DeadTime     transport delay by time, not by sample count
  Fopdt        first order plus dead time:      y' = (base + K*u + d - y) / tau
  Integrating  level-like process:              y' = k * (u - u_balance + d)
  Valve        actuator lag, stiction (stick band + slip), stuck, opening limit, capacity
  Transmitter  noise, failure (value frozen, quality BAD)
  Pid          CENTUM-style PI(D) in velocity form, proportional band in %, integral time in s; bumpless by construction
  Disturbance  slow Ornstein-Uhlenbeck load so a healthy loop is never a flat line
"""
from __future__ import annotations

import random
from collections import deque


def clamp(x: float, lo: float = 0.0, hi: float = 100.0) -> float:
    return lo if x < lo else hi if x > hi else x


class DeadTime:
    def __init__(self, dead_s: float, value: float):
        self.dead_s = dead_s
        self.hist: deque = deque([(-1e9, value)])
        self.t = 0.0

    def push(self, dt: float, value: float) -> float:
        self.t += dt
        self.hist.append((self.t, value))
        cutoff = self.t - self.dead_s
        while len(self.hist) > 1 and self.hist[1][0] <= cutoff:
            self.hist.popleft()
        return self.hist[0][1]


class Fopdt:
    """Self-regulating process. y in % of PV span, u in % (valve opening or the process input)."""

    def __init__(self, k: float, tau: float, dead: float, base: float, u0: float = 50.0):
        self.k, self.tau, self.base = k, tau, base
        self.delay = DeadTime(dead, u0)
        self.y = base + k * u0

    def set_dynamics(self, tau: float | None = None, dead: float | None = None):
        if tau is not None:
            self.tau = tau
        if dead is not None:
            self.delay.dead_s = dead

    def step(self, dt: float, u: float, d: float = 0.0) -> float:
        ud = self.delay.push(dt, u)
        target = self.base + self.k * ud + d
        self.y += (target - self.y) * min(1.0, dt / self.tau)
        self.y = clamp(self.y, -5.0, 105.0)
        return self.y


class Integrating:
    """Level-like process: rate of change follows the inflow/outflow imbalance."""

    def __init__(self, k: float, dead: float, y0: float, u_balance: float = 50.0):
        self.k, self.u_balance = k, u_balance
        self.delay = DeadTime(dead, u_balance)
        self.y = y0

    def step(self, dt: float, u: float, d: float = 0.0) -> float:
        ud = self.delay.push(dt, u)
        # outflow valve (u) lowers the level; d is extra inflow in % of the balance flow
        self.y += self.k * ((self.u_balance + d) - ud) * dt
        self.y = clamp(self.y, 0.0, 100.0)
        return self.y


class Valve:
    """Positioner + valve. position follows the demand with a lag; stiction holds it until the demand has moved more
    than the stick band, then it slips past by `slip`. `stuck` freezes it; `max_open` limits travel; `capacity` scales
    what the open valve delivers (a supply pressure drop lowers it).

    `jump` > 0 selects the two-parameter stick-slip model (Choudhury et al. 2005) instead: the stem holds until the demand
    has moved more than `stick_band` (S, deadband + stickband) from it, then breaks free and jumps by `jump` (J <= S), so
    while the demand keeps moving the position LAGS it by S - J to S and moves in jumps of J; a reversal needs 2S - J of
    travel. This is the sticking valve a positioner reading shows (VP sticks and lags OP) and that limit-cycles in closed
    loop (CHG-274: the old model slipped PAST the demand, VP never lagged OP by more than the band and the cascade slave
    did not cycle, so the scenario could not show a sticking valve)."""

    def __init__(self, tau: float = 1.5, position: float = 50.0):
        self.tau = tau
        self.position = position
        self.stick_band = 0.0
        self.slip = 0.0
        self.jump = 0.0
        self.stuck = False
        self.max_open = 100.0
        self.capacity = 1.0
        self._held = position

    def step(self, dt: float, demand: float) -> float:
        demand = clamp(demand, 0.0, self.max_open)
        if self.stuck:
            return self.position
        if self.stick_band > 0.0 and self.jump > 0.0:
            gap = demand - self._held
            if abs(gap) > self.stick_band:
                lag = self.stick_band - min(self.jump, self.stick_band)
                self._held = clamp(demand - (lag if gap > 0 else -lag), 0.0, self.max_open)
            target = self._held
        elif self.stick_band > 0.0:
            gap = demand - self._held
            if abs(gap) > self.stick_band:
                # slip: jumps past the static band, overshooting by `slip` in the direction of travel
                self._held = clamp(demand + (self.slip if gap > 0 else -self.slip), 0.0, self.max_open)
            target = self._held
        else:
            target = demand
            self._held = demand
        self.position += (target - self.position) * min(1.0, dt / self.tau)
        return self.position

    def flow(self) -> float:
        """What the valve delivers to the process, in % of the full-open, full-capacity flow."""
        return self.position * self.capacity


class Transmitter:
    def __init__(self, noise: float = 0.15, rng: random.Random | None = None):
        self.noise = noise
        self.rng = rng or random.Random(1)
        self.failed = False
        self.bias = 0.0
        self.value = None

    @property
    def quality(self) -> str:
        return "BAD" if self.failed else "GOOD"

    def read(self, true_value: float) -> float:
        if self.failed and self.value is not None:
            return self.value                      # frozen at the last value, quality BAD
        self.value = clamp(true_value + self.bias + self.rng.gauss(0.0, self.noise), -5.0, 105.0)
        return self.value


class Pid:
    """CENTUM PID in velocity form, all in % of span. direct=True: output rises when PV rises above SP."""

    def __init__(self, pb: float, ti: float, td: float = 0.0, direct: bool = False):
        self.pb, self.ti, self.td, self.direct = pb, ti, td, direct
        self._e1 = None
        self._e2 = None

    def retune(self, pb: float | None = None, ti: float | None = None):
        if pb is not None:
            self.pb = pb
        if ti is not None:
            self.ti = ti

    def reset(self):
        """Called while the block is not controlling (MAN, IMAN, tracking): the next AUT/CAS scan starts bumpless."""
        self._e1 = self._e2 = None

    def step(self, dt: float, sp: float, pv: float, mv: float) -> float:
        e = (pv - sp) if self.direct else (sp - pv)
        if self._e1 is None:
            self._e1 = self._e2 = e
        kc = 100.0 / self.pb
        d_mv = kc * ((e - self._e1) + dt / self.ti * e + self.td / dt * (e - 2 * self._e1 + self._e2))
        self._e2, self._e1 = self._e1, e
        return clamp(mv + d_mv)


class Disturbance:
    """Slow random load (Ornstein-Uhlenbeck) plus an optional step offset set by a scenario."""

    def __init__(self, sigma: float, tau: float = 120.0, rng: random.Random | None = None):
        self.sigma, self.tau = sigma, tau
        self.rng = rng or random.Random(2)
        self.x = 0.0
        self.offset = 0.0

    def step(self, dt: float) -> float:
        a = min(1.0, dt / self.tau)
        self.x += -a * self.x + self.sigma * (2.0 * a) ** 0.5 * self.rng.gauss(0.0, 1.0)
        return self.x + self.offset
