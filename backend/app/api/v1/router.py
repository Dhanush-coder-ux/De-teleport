from fastapi import APIRouter

from app.api.v1 import auth, devices, health, ice, sessions, signaling

api_v1_router = APIRouter(prefix="/api/v1")
api_v1_router.include_router(health.router)
api_v1_router.include_router(auth.router)
api_v1_router.include_router(devices.router)
api_v1_router.include_router(ice.router)
api_v1_router.include_router(sessions.router)
api_v1_router.include_router(signaling.router)
