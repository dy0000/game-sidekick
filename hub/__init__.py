"""Game Sidekick shared multi-game AI Hub (memory, brain, and push-adapter CoopBridge/v1)."""
from .brain import SidekickBrain, BUILTIN_PERSONAS
from .memory import SidekickMemoryStore
from .push_bridge import PushAdapterBridge, DST_PERMISSION_SPECS

__all__ = [
    "BUILTIN_PERSONAS",
    "DST_PERMISSION_SPECS",
    "PushAdapterBridge",
    "SidekickBrain",
    "SidekickMemoryStore",
]
