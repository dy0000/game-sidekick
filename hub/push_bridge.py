"""CoopBridge/v1 hub bridge for pull-based / sandboxed game adapters (e.g. DST Lua Mod).

Games like Don't Starve Together run inside a Lua sandbox without a listening TCP socket,
so the game mod periodically POSTs its live snapshot to /api/adapter/<game_id>/sync using
TheSim:QueryServer and picks up queued orders in the response.

This bridge turns that sync loop into a first-class CoopBridge/v1 endpoint so the exact
same WebUI, Voice Daemon, Python SDK, and MCP Server can control Stardew Valley, DST,
and future games identically!
"""
from __future__ import annotations

import threading
import hashlib
import time
import uuid
from pathlib import Path
from typing import Any, Callable

from .brain import SidekickBrain, resolve_persona_profile
from .memory import SidekickMemoryStore


DST_PERMISSION_SPECS: list[tuple[str, str, int, bool]] = [
    # (key, label, tier, default_enabled)
    ("gather", "采集草枝浆果", 1, True),
    ("chop", "砍树伐木", 1, True),
    ("mine", "挖矿采石", 1, True),
    ("fuel_fire", "营地添柴生火", 1, True),
    ("store", "资源存箱整理", 2, True),
    ("follow", "跟随保护房主", 2, True),
    ("cook", "营地烹饪做饭", 2, False),
    ("combat", "协助战斗打猎狗", 3, False),
]


class PushAdapterBridge:
    PROTOCOL = "coop-bridge/v1"

    def __init__(
        self,
        *,
        game_id: str,
        version: str,
        data_dir: Path,
        config_loader: Callable[[], tuple[dict[str, Any], dict[str, str]]],
        auto_summon_setter: Callable[[bool], bool] | None = None,
        stale_seconds: float = 15.0,
        banter_interval_s: float = 75.0,
    ):
        self.game_id = game_id
        self.version = version
        self.data_dir = Path(data_dir)
        self._config_loader = config_loader
        self._auto_summon_setter = auto_summon_setter
        self._stale_seconds = stale_seconds
        self._banter_interval_s = banter_interval_s
        self._last_banter_at = 0.0
        self._banter_in_flight = False
        self._banter_index = 0
        self._banter_count = 0

        self._lock = threading.Lock()
        self._session_id = uuid.uuid4().hex
        self._revision = 0
        self._last_sync_at = 0.0
        self._world_id = "default"
        self._state: dict[str, Any] = {}
        self._pending_orders: list[dict[str, Any]] = []
        self._receipts: dict[str, dict[str, Any]] = {}
        self._events: list[dict[str, Any]] = []
        self._event_seq = 0
        self._seen_inbound_ids: set[str] = set()

        self.memory = SidekickMemoryStore(self.data_dir / "memory" / f"{game_id}-default.json")
        self._peer_books: dict[str, SidekickMemoryStore] = {}
        self.brain = SidekickBrain(game_id=game_id, memory=self.memory, config_loader=config_loader)

    def _now_ms(self) -> int:
        return int(time.time() * 1000)

    def is_connected(self) -> bool:
        with self._lock:
            return self._last_sync_at > 0 and (time.monotonic() - self._last_sync_at) <= self._stale_seconds

    def _push_event_locked(
        self,
        kind: str,
        actor_id: str,
        actor_name: str,
        text: str,
        data: dict[str, Any] | None = None,
    ) -> dict[str, Any]:
        self._event_seq += 1
        ev = {
            "seq": self._event_seq,
            "at": self._now_ms(),
            "kind": kind,
            "actor_id": str(actor_id),
            "actor_name": str(actor_name),
            "text": str(text)[:400],
            "data": data or {},
        }
        self._events.append(ev)
        if len(self._events) > 256:
            self._events = self._events[-256:]
        return ev

    def _ensure_world_memory_locked(self, world_id: str) -> None:
        clean = "".join(c for c in str(world_id or "default") if c.isalnum() or c in ("-", "_"))[:64] or "default"
        if clean != self._world_id:
            self._world_id = clean
            self._peer_books.clear()
            self.memory = SidekickMemoryStore(self.data_dir / "memory" / f"{self.game_id}-{clean}.json")
            self.brain = SidekickBrain(game_id=self.game_id, memory=self.memory, config_loader=self._config_loader)

    def _peer_book_locked(self, peer_id: str) -> SidekickMemoryStore:
        if peer_id not in self._peer_books:
            suffix = hashlib.sha256(peer_id.encode()).hexdigest()[:24]
            path = self.data_dir / "memory" / f"{self.game_id}-{self._world_id}-{suffix}.json"
            self._peer_books[peer_id] = SidekickMemoryStore(path)
        return self._peer_books[peer_id]

    def handle_game_sync(self, payload: dict[str, Any]) -> dict[str, Any]:
        """Called by the game mod (e.g. DST Lua TheSim:QueryServer) on every heartbeat."""
        inbound_chats: list[dict[str, Any]] = []
        banter = None
        cfg, _ = self._config_loader()
        persona = resolve_persona_profile(cfg)

        with self._lock:
            incoming_session = str(payload.get("session_id") or "").strip()
            if incoming_session and incoming_session != self._session_id:
                self._session_id = incoming_session
                self._receipts.clear()
                self._pending_orders.clear()
                self._events.clear()
                self._seen_inbound_ids.clear()
            self._last_sync_at = time.monotonic()
            self._revision += 1

            world_id = str(payload.get("world_id") or "default")
            self._ensure_world_memory_locked(world_id)
            self._state = dict(payload)

            # Apply order ACKs reported by the game
            for ack in payload.get("acks") or []:
                if not isinstance(ack, dict):
                    continue
                order_id = str(ack.get("order_id") or "")
                accepted = bool(ack.get("accepted", True))
                reason = str(ack.get("reason") or "")
                detail = str(ack.get("detail") or reason or ("已生效" if accepted else "已拒绝"))
                for rec in self._receipts.values():
                    if rec.get("order_id") == order_id:
                        rec["command_status"] = "committed" if accepted else "rejected"
                        if not accepted and reason:
                            rec["rejection_code"] = reason
                        rec["detail"] = detail
                self._push_event_locked(
                    "order_ack",
                    str(ack.get("actor_id") or "host"),
                    str(ack.get("actor_name") or "伙伴"),
                    detail,
                    {"order_id": order_id, "accepted": accepted},
                )

            # Ingest game events (partner speech, milestones, alerts, player /ai chat)
            for ev in payload.get("events") or []:
                if not isinstance(ev, dict):
                    continue
                ev_id = str(ev.get("id") or "")
                if ev_id and ev_id in self._seen_inbound_ids:
                    continue
                if ev_id:
                    self._seen_inbound_ids.add(ev_id)
                    if len(self._seen_inbound_ids) > 512:
                        self._seen_inbound_ids = set(list(self._seen_inbound_ids)[-256:])

                kind = str(ev.get("kind") or "milestone")
                actor_id = str(ev.get("actor_id") or "host")
                actor_name = str(ev.get("actor_name") or "AI 伙伴")
                text = str((ev.get("reason") if kind == "auto_plan" else None) or ev.get("text") or "").strip()
                if not text:
                    continue

                if kind in ("host_chat", "companion_notice", "auto_plan"):
                    peer_id = str(ev.get("peer_id") or "")
                    peer = next((p for p in payload.get("peers") or [] if p.get("actor_id") == peer_id), None)
                    if not peer:
                        continue
                    inbound_chats.append(
                        {
                            "peer_id": peer_id,
                            "scene": {"clock":payload.get("clock") or {}, "companion":peer},
                            "session": self._session_id, "brain":self.brain, "book":self._peer_book_locked(peer_id),
                            "peer_name": str(ev.get("peer_name") or actor_name),
                            "mode": "plan" if kind == "auto_plan" else str(ev.get("mode") or "chat"),
                            "turn": ev.get("turn"),
                            "caller_userid": ev.get("caller_userid"),
                            "text": text,
                        }
                    )
                else:
                    if kind == "work_summary":
                        day = int((payload.get("clock") or {}).get("day") or 1)
                        self._peer_book_locked(actor_id).note(day, "work_summary", text, tag="dst_day")
                        kind = "milestone"
                    data = dict(ev["data"]) if isinstance(ev.get("data"), dict) else {}
                    self._push_event_locked(kind, actor_id, actor_name, text, data)

            # Apply player commands first, so their turn change invalidates older banter.
            orders = sorted(self._pending_orders, key=lambda order: order.get("mode") == "banter")
            self._pending_orders.clear()
            interval = cfg.get("CoopPeerBanterIntervalSeconds", self._banter_interval_s)
            if type(interval) not in (int, float) or not 0 < interval < float("inf"):
                interval = self._banter_interval_s
            if (not inbound_chats and not orders and not self._banter_in_flight and cfg.get("CoopPeerBanter", True)
                    and (not self._last_banter_at or self._last_sync_at - self._last_banter_at >= interval)):
                peers = [p for p in payload.get("peers") or [] if p.get("running") and p.get("actor_id")]
                if len(peers) >= 2:
                    i = self._banter_index % len(peers)
                    peer_a = peers[i]
                    others = peers[i + 1:] + peers[:i]
                    shard = peer_a.get("shard_id", peer_a.get("location"))
                    peer_b = next((p for p in others if p.get("shard_id", p.get("location")) == shard), others[0])
                    self._banter_in_flight = True
                    self._banter_index += 1
                    banter = (self._session_id, self.brain, payload.get("clock") or {}, peer_a, peer_b,
                              self._peer_book_locked(peer_a["actor_id"]), self._peer_book_locked(peer_b["actor_id"]))

        # Process any in-game /ai chats asynchronously so the Lua sync call returns instantaneously!
        for item in inbound_chats:
            threading.Thread(
                target=self._run_brain_reply,
                args=(item,),
                daemon=True,
            ).start()
        if banter is not None:
            threading.Thread(target=self._run_peer_banter, args=banter, daemon=True).start()

        return {
            "ok": True,
            "protocol": self.PROTOCOL,
            "session_id": self._session_id,
            "orders": orders,
            "config": {
                "model_enabled": self.brain.is_model_configured(),
                "auto_summon": bool(cfg.get("CoopAutoSummon", True)),
                "persona": persona,
                "goal": str(cfg.get("CoopGoal") or ""),
            },
        }

    def _run_peer_banter(
        self, session: str, brain: SidekickBrain, clock: dict[str, Any], peer_a: dict[str, Any], peer_b: dict[str, Any],
        book_a: SidekickMemoryStore, book_b: SidekickMemoryStore,
    ) -> None:
        def send(peer: dict[str, Any], result: tuple[str, str | None, bool], meta: dict[str, Any]) -> bool:
            reply, directive, used_model = result
            with self._lock:
                if session != self._session_id or brain is not self.brain:
                    return False
                self._pending_orders.append({
                    "op": "brain_reply", "order_id": f"ord-{uuid.uuid4().hex[:8]}", "peer_id": peer["actor_id"],
                    "mode": "banter", "turn": peer.get("turn", 0), "used_model": used_model,
                    "reply": reply, "directive": directive or "",
                })
                self._push_event_locked("peer_chat", peer["actor_id"], peer["name"], reply, {"banter": True, **meta})
                return True

        try:
            first = brain.respond_peer_banter(speaker=peer_a, partner=peer_b, clock=clock, memory=book_a)
            if not send(peer_a, first, {"to": peer_b["name"]}):
                return
            second = brain.respond_peer_banter(speaker=peer_b, partner=peer_a, clock=clock, memory=book_b,
                                               incoming_line=first[0], incoming_speaker=peer_a["name"])
            if send(peer_b, second, {"reply_to": peer_a["name"]}):
                with self._lock:
                    self._banter_count += 1
        finally:
            with self._lock:
                self._last_banter_at = time.monotonic()
                self._banter_in_flight = False

    def _run_brain_reply(self, item: dict[str, Any]) -> None:
        peer_id, mode, user_text = item["peer_id"], item["mode"], item["text"]
        res = item["brain"].respond_chat(
            user_text=user_text,
            mode=mode,
            partner_name=item["peer_name"] or "小麦",
            world_snapshot=item["scene"],
            memory=item["book"],
        )
        reply = str(res.get("reply") or "").strip()
        directive = res.get("directive")
        used_model = bool(res.get("used_model"))
        if mode == "plan" and not reply and directive is None:
            return
        with self._lock:
            if item["session"] != self._session_id:
                return
            order_id = f"ord-{uuid.uuid4().hex[:8]}"
            self._pending_orders.append(
                {
                    "order_id": order_id,
                    "op": "brain_reply",
                    "peer_id": peer_id,
                    "mode": mode,
                    "turn": item["turn"],
                    "used_model": used_model,
                    "caller_userid": item["caller_userid"],
                    "fallback_text": user_text if mode == "chat" and not used_model else None,
                    "reply": reply,
                    "directive": directive or "",
                }
            )

    # ---------- CoopBridge/v1 Standard Endpoints ----------
    def capabilities(self) -> dict[str, Any]:
        return {
            "protocol": self.PROTOCOL,
            "game_id": self.game_id,
            "version": self.version,
            "role": "coop_host" if self.is_connected() else "title",
            "ready": self.is_connected(),
            "readonly_endpoints": [
                "/coop/v1/capabilities",
                "/coop/v1/observe",
                "/coop/v1/tools",
                "/coop/v1/receipts/{id}",
                "/coop/v1/events",
            ],
            "control_ops": [
                "summon",
                "dismiss",
                "set_auto_summon",
                "pause",
                "resume",
                "set_goal",
                "advise",
                "set_perms",
            ],
            "permission_specs": [
                {"key": k, "label": lbl, "tier": tier, "default": dft}
                for k, lbl, tier, dft in DST_PERMISSION_SPECS
            ],
        }

    def observe(self) -> dict[str, Any]:
        cfg, _ = self._config_loader()
        auto_summon = bool(cfg.get("CoopAutoSummon", True))
        with self._lock:
            connected = self._last_sync_at > 0 and (time.monotonic() - self._last_sync_at) <= self._stale_seconds
            if not connected:
                return {
                    "protocol": self.PROTOCOL,
                    "observed_at": self._now_ms(),
                    "revision": self._revision,
                    "session_id": self._session_id,
                    "game_id": self.game_id,
                    "run_identity": None,
                    "role": "title",
                    "ready": False,
                    "phase": "idle",
                    "maintenance": {"release": "never-acquired", "pendingActions": 0, "pendingTransactions": 0, "blockers": []},
                    "live_state": {"peers": []},
                    "game_data": {"online_count": 0, "auto_summon": auto_summon, "peer_banter_count": self._banter_count},
                }

            st = self._state
            peers = list(st.get("peers") or [])
            any_running = any(bool(p.get("running")) for p in peers)
            gd = dict(st.get("game_data") or {})
            gd.setdefault("online_count", int(gd.get("online_count", 1)))
            gd["auto_summon"] = bool(gd.get("auto_summon", auto_summon))
            gd["latest_event_seq"] = self._event_seq
            gd["peer_banter_count"] = self._banter_count

            return {
                "protocol": self.PROTOCOL,
                "observed_at": self._now_ms(),
                "revision": self._revision,
                "session_id": self._session_id,
                "game_id": self.game_id,
                "run_identity": {
                    "gameId": self.game_id,
                    "nativeDomain": "dst-world-host",
                    "nativeId": f"world_{self._world_id}:host",
                    "kind": "activity",
                },
                "role": "coop_host",
                "ready": True,
                "phase": "running" if any_running else "idle",
                "maintenance": {
                    "release": "owned" if any_running else "never-acquired",
                    "pendingActions": len(self._pending_orders),
                    "pendingTransactions": 0,
                    "blockers": [],
                },
                "live_state": {
                    "clock": st.get("clock") or {},
                    "host": st.get("host") or {},
                    "peers": peers,
                },
                "game_data": gd,
            }

    def tools(self) -> dict[str, Any]:
        with self._lock:
            peers = list(self._state.get("peers") or [])
        return {
            "protocol": self.PROTOCOL,
            "role": "coop_host" if self.is_connected() else "title",
            "peers": [
                {
                    "actor_id": str(p.get("actor_id") or ""),
                    "name": str(p.get("name") or "伙伴"),
                    "capabilities": list(p.get("permissions") or []),
                }
                for p in peers
            ],
            "permission_specs": [
                {"key": k, "label": lbl, "tier": tier, "default": dft}
                for k, lbl, tier, dft in DST_PERMISSION_SPECS
            ],
        }

    def _resolve_peer_locked(self, peer_id: str, peer_name: str) -> tuple[str, str, str | None]:
        peers = list(self._state.get("peers") or [])
        if not peers:
            return "", "", "no_coop_peer_online"
        if peer_id:
            for p in peers:
                if str(p.get("actor_id") or "") == peer_id:
                    return peer_id, str(p.get("name") or peer_id), None
            return "", "", "peer_not_found"
        if peer_name:
            matches = [p for p in peers if str(p.get("name") or "").lower() == peer_name.lower()]
            if len(matches) == 1:
                return str(matches[0].get("actor_id") or ""), str(matches[0].get("name") or ""), None
            return "", "", "ambiguous_peer" if len(matches) > 1 else "peer_not_found"
        if len(peers) == 1:
            return str(peers[0].get("actor_id") or ""), str(peers[0].get("name") or ""), None
        return "", "", "ambiguous_peer"

    def control(self, body: dict[str, Any]) -> dict[str, Any]:
        command_id = str(body.get("command_id") or f"cmd-{uuid.uuid4().hex[:10]}").strip()
        req_session = str(body.get("session_id") or "").strip()
        op = str(body.get("op") or "").strip()
        now = self._now_ms()

        with self._lock:
            if command_id in self._receipts:
                return dict(self._receipts[command_id])

            def record(status: str, detail: str, *, rejection_code: str | None = None, peer_id: str | None = None, order_id: str | None = None) -> dict[str, Any]:
                rec = {
                    "protocol": self.PROTOCOL,
                    "command_id": command_id,
                    "session_id": self._session_id,
                    "command_status": status,
                    "rejection_code": rejection_code,
                    "op": op,
                    "peer_id": peer_id,
                    "order_id": order_id,
                    "detail": detail,
                    "at": now,
                }
                self._receipts[command_id] = rec
                if len(self._receipts) > 200:
                    oldest = next(iter(self._receipts))
                    self._receipts.pop(oldest, None)
                return dict(rec)

            if req_session and req_session != self._session_id:
                return record("rejected", "session_id mismatch", rejection_code="stale_session")

            if op == "set_auto_summon":
                enabled = bool(body.get("enabled"))
                if self._auto_summon_setter is not None:
                    self._auto_summon_setter(enabled)
                order_id = f"ord-{uuid.uuid4().hex[:8]}"
                if self._last_sync_at > 0:
                    self._pending_orders.append({"order_id": order_id, "op": "set_auto_summon", "enabled": enabled})
                return record("committed", "已开启进房自动召唤 AI 伙伴" if enabled else "已关闭进房自动召唤", order_id=order_id)

            connected = self._last_sync_at > 0 and (time.monotonic() - self._last_sync_at) <= self._stale_seconds
            if not connected:
                return record("rejected", "未检测到运行中的饥荒联机版世界（请启用 Mod 并进入房主世界）", rejection_code="world_not_ready")

            if op == "summon":
                order_id = f"ord-{uuid.uuid4().hex[:8]}"
                self._pending_orders.append(
                    {
                        "order_id": order_id,
                        "op": "summon",
                        "name": str(body.get("peer_name") or "").strip()[:24],
                    }
                )
                return record("accepted", "已通知饥荒房主世界召唤一位新的 AI 伙伴！", order_id=order_id)

            pid, pname, err = self._resolve_peer_locked(str(body.get("peer_id") or ""), str(body.get("peer_name") or ""))
            if err:
                msg = {
                    "no_coop_peer_online": "当前没有在线的 AI 伙伴，请先点「+ 手动召唤 AI 伙伴」。",
                    "ambiguous_peer": "当前有多位在线伙伴，请先在「目标帮手」里选定一位！",
                    "peer_not_found": "找不到指定的在线伙伴，请刷新列表后重试。",
                }.get(err, err)
                return record("rejected", msg, rejection_code=err)

            if op in ("pause", "resume", "dismiss"):
                order_id = f"ord-{uuid.uuid4().hex[:8]}"
                self._pending_orders.append({"order_id": order_id, "op": op, "peer_id": pid})
                label = {"pause": "已发送暂停指令", "resume": "已发送恢复指令", "dismiss": "已通知伙伴暂别营地"}[op]
                return record("accepted", f"{label}（{pname}）", peer_id=pid, order_id=order_id)

            if op in ("set_goal", "advise"):
                text = str(body.get("text") or "").strip()[:300]
                if not text:
                    return record("rejected", "内容不能为空", rejection_code="empty_text", peer_id=pid)
                order_id = f"ord-{uuid.uuid4().hex[:8]}"
                self._pending_orders.append({"order_id": order_id, "op": op, "peer_id": pid, "text": text})
                return record("accepted", f"已下发给 {pname}：{text}", peer_id=pid, order_id=order_id)

            if op == "set_perms":
                key = str(body.get("key") or "").strip()
                valid_keys = {k for k, _, _, _ in DST_PERMISSION_SPECS}
                if key not in valid_keys or not isinstance(body.get("enabled"), bool):
                    return record("rejected", f"不支持的权限项：{key}", rejection_code="invalid_perm_args", peer_id=pid)
                order_id = f"ord-{uuid.uuid4().hex[:8]}"
                self._pending_orders.append({"order_id": order_id, "op": "set_perms", "peer_id": pid, "key": key, "enabled": body["enabled"]})
                return record("accepted", f"已向 {pname} 下发权限更新：{key}={'开' if body['enabled'] else '关'}", peer_id=pid, order_id=order_id)

            return record("rejected", f"饥荒适配器暂不支持操作：{op}", rejection_code="unsupported_op", peer_id=pid)

    def chat(self, body: dict[str, Any]) -> dict[str, Any]:
        command_id = str(body.get("command_id") or f"chat-{uuid.uuid4().hex[:10]}").strip()
        text = str(body.get("text") or "").strip()[:300]
        mode = str(body.get("mode") or "chat").strip()
        if mode not in ("chat", "advice", "remember", "forget"):
            mode = "chat"
        now = self._now_ms()

        with self._lock:
            if command_id in self._receipts:
                return dict(self._receipts[command_id])
            if body.get("session_id") and body["session_id"] != self._session_id:
                return {"protocol":self.PROTOCOL, "command_id":command_id, "session_id":self._session_id,
                        "command_status":"rejected", "rejection_code":"stale_session", "op":"chat",
                        "detail":"世界已切换，请向当前伙伴重新发言。", "at":now}
            if not text:
                rec = {
                    "protocol": self.PROTOCOL,
                    "command_id": command_id,
                    "session_id": self._session_id,
                    "command_status": "rejected",
                    "rejection_code": "empty_text",
                    "op": "chat",
                    "detail": "消息不能为空",
                    "at": now,
                }
                self._receipts[command_id] = rec
                return dict(rec)

            connected = self._last_sync_at > 0 and (time.monotonic() - self._last_sync_at) <= self._stale_seconds
            if not connected:
                rec = {
                    "protocol": self.PROTOCOL,
                    "command_id": command_id,
                    "session_id": self._session_id,
                    "command_status": "rejected",
                    "rejection_code": "world_not_ready",
                    "op": "chat",
                    "detail": "请先启动饥荒联机版并进入世界",
                    "at": now,
                }
                self._receipts[command_id] = rec
                return dict(rec)

            pid, pname, err = self._resolve_peer_locked(str(body.get("peer_id") or ""), str(body.get("peer_name") or ""))
            if err:
                rec = {
                    "protocol": self.PROTOCOL,
                    "command_id": command_id,
                    "session_id": self._session_id,
                    "command_status": "rejected",
                    "rejection_code": err,
                    "op": "chat",
                    "detail": {
                        "no_coop_peer_online": "还没有在线的饥荒 AI 伙伴，请先召唤一位！",
                        "ambiguous_peer": "当前有多位在线伙伴，请先在「目标帮手」里选定一位！",
                        "peer_not_found": "找不到指定的在线伙伴，请刷新列表后重试。",
                    }.get(err, err),
                    "at": now,
                }
                self._receipts[command_id] = rec
                return dict(rec)

            order_id = f"ord-{uuid.uuid4().hex[:8]}"
            rec = {
                "protocol": self.PROTOCOL,
                "command_id": command_id,
                "session_id": self._session_id,
                "command_status": "accepted",
                "rejection_code": None,
                "op": "chat",
                "peer_id": pid,
                "order_id": order_id,
                "detail": f"已发给 {pname}",
                "at": now,
            }
            self._receipts[command_id] = rec

            self._pending_orders.append({"order_id":order_id, "op":"player_chat", "peer_id":pid,
                                         "text":text, "mode":mode})
            return dict(rec)

    def receipt(self, command_id: str) -> dict[str, Any]:
        with self._lock:
            if command_id in self._receipts:
                return dict(self._receipts[command_id])
        return {"protocol": self.PROTOCOL, "command_id": command_id, "unknown": True}

    def events(self, after: int = 0, limit: int = 50) -> dict[str, Any]:
        after_i = max(0, int(after))
        lim = max(1, min(int(limit), 200))
        with self._lock:
            all_after = [dict(e) for e in self._events if int(e["seq"]) > after_i]
            matched = all_after[-lim:] if after_i == 0 else all_after[:lim]
            next_cursor = matched[-1]["seq"] if matched else max(after_i, self._event_seq)
        return {
            "protocol": self.PROTOCOL,
            "after": after_i,
            "next_cursor": next_cursor,
            "events": matched,
        }
