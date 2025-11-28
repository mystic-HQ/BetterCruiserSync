using BepInEx;
using BepInEx.Logging;
using GameNetcodeStuff;
using HarmonyLib;
using System;
using System.Collections;
using System.Linq;
using Unity.Netcode;
using UnityEngine;
using Vector3 = UnityEngine.Vector3;

namespace BetterCruiserSync
{
    [BepInPlugin("MysticDEV.BetterCruiserSync", "BetterCruiserSync", "1.0.3")]
    public class CruiserSyncFixPlugin : BaseUnityPlugin
    {
        private static ManualLogSource? logger;
        private readonly Harmony harmony = new Harmony("MysticDEV.BetterCruiserSync");

        private void Awake()
        {
            logger = Logger;
            harmony.PatchAll(typeof(CruiserSyncFixPlugin));
            logger.LogInfo("[BetterCruiserSync] Plugin loaded!");
        }

        // HOST ONLY: Intercept when clients send MagnetCarServerRpc and force a ClientRpc response
        [HarmonyPatch(typeof(VehicleController), "MagnetCarServerRpc")]
        [HarmonyPostfix]
        private static void MagnetCarServerRpcPostfix(VehicleController __instance, Vector3 targetPosition, Vector3 targetRotation, int playerWhoSent)
        {
            // Only run on host
            if (!GameNetworkManager.Instance.isHostingGame)
                return;

            // If the cruiser is magnetized, always send back the current state to all clients
            if (__instance.magnetedToShip)
            {
                logger?.LogInfo($"[BetterCruiserSync] HOST: Received ServerRpc from player {playerWhoSent}, sending current magnet state to all clients");

                Traverse vehicleTraverse = Traverse.Create(__instance);
                Vector3 currentMagnetPos = vehicleTraverse.Field("magnetTargetPosition").GetValue<Vector3>();
                Quaternion currentMagnetRot = vehicleTraverse.Field("magnetTargetRotation").GetValue<Quaternion>();

                logger?.LogInfo($"[BetterCruiserSync] HOST: Current state - Pos: {currentMagnetPos}, Rot: {currentMagnetRot.eulerAngles}");

                // Send the current state to ALL clients
                __instance.MagnetCarClientRpc(currentMagnetPos, currentMagnetRot.eulerAngles, playerWhoSent);
            }
        }

        // HOST ONLY: When a new client connects, send them the cruiser state
        [HarmonyPatch(typeof(StartOfRound), "OnClientConnect")]
        [HarmonyPostfix]
        private static void OnClientConnectPostfix(ulong clientId)
        {
            // Only run on host
            if (!GameNetworkManager.Instance.isHostingGame)
                return;

            logger?.LogInfo($"[BetterCruiserSync] HOST: Client {clientId} connected, checking cruiser state...");

            // Wait briefly before sending cruiser state
            StartOfRound.Instance.StartCoroutine(SendCruiserStateToNewClient(clientId));
        }

        private static IEnumerator SendCruiserStateToNewClient(ulong clientId)
        {
            // Short wait for network to stabilize
            logger?.LogInfo($"[BetterCruiserSync] HOST: Waiting briefly for client {clientId} connection to stabilize...");
            yield return new WaitForSeconds(5f);

            // Find the cruiser
            VehicleController cruiser = StartOfRound.Instance.attachedVehicle;

            if (cruiser != null && cruiser.magnetedToShip)
            {
                logger?.LogInfo($"[BetterCruiserSync] HOST: Sending cruiser state to new client {clientId}");

                Traverse vehicleTraverse = Traverse.Create(cruiser);
                Vector3 magnetPos = vehicleTraverse.Field("magnetTargetPosition").GetValue<Vector3>();
                Quaternion magnetRot = vehicleTraverse.Field("magnetTargetRotation").GetValue<Quaternion>();

                logger?.LogInfo($"[BetterCruiserSync] HOST: Cruiser state - Pos: {magnetPos}, Rot: {magnetRot.eulerAngles}");

                // Send state to all clients (they'll update if needed)
                cruiser.MagnetCarClientRpc(magnetPos, magnetRot.eulerAngles, (int)clientId);
            }
            else
            {
                logger?.LogInfo($"[BetterCruiserSync] HOST: No magnetized cruiser found");
            }
        }

        // CLIENT ONLY: Request sync from host when joining
        [HarmonyPatch(typeof(VehicleController), "Start")]
        [HarmonyPostfix]
        private static void VehicleStartPatch(VehicleController __instance)
        {
            if (!GameNetworkManager.Instance.isHostingGame)
            {
                __instance.StartCoroutine(RequestSyncFromHost(__instance));
            }
        }

        // Trigger sync when game starts (lever pulled)
        [HarmonyPatch(typeof(StartOfRound), "StartGame")]
        [HarmonyPostfix]
        private static void StartGamePostfix()
        {
            logger?.LogInfo("[BetterCruiserSync] Game started (lever pulled), checking cruiser sync...");

            VehicleController cruiser = StartOfRound.Instance.attachedVehicle;
            if (cruiser != null)
            {
                if (GameNetworkManager.Instance.isHostingGame)
                {
                    // HOST: Send current state to all clients
                    StartOfRound.Instance.StartCoroutine(SendCruiserStateOnGameStart(cruiser));
                }
                else
                {
                    // CLIENT: Request sync from host
                    StartOfRound.Instance.StartCoroutine(RequestSyncOnGameStart(cruiser));
                }
            }
        }

        private static IEnumerator SendCruiserStateOnGameStart(VehicleController cruiser)
        {
            yield return new WaitForSeconds(1f);

            if (cruiser.magnetedToShip)
            {
                logger?.LogInfo("[BetterCruiserSync] HOST: Game started, sending cruiser state to all clients");

                Traverse vehicleTraverse = Traverse.Create(cruiser);
                Vector3 magnetPos = vehicleTraverse.Field("magnetTargetPosition").GetValue<Vector3>();
                Quaternion magnetRot = vehicleTraverse.Field("magnetTargetRotation").GetValue<Quaternion>();

                cruiser.MagnetCarClientRpc(magnetPos, magnetRot.eulerAngles, 0);
            }
        }

        private static IEnumerator RequestSyncOnGameStart(VehicleController cruiser)
        {
            yield return new WaitForSeconds(1f);

            if (cruiser.magnetedToShip)
            {
                Traverse vehicleTraverse = Traverse.Create(cruiser);
                Vector3 magnetTargetPos = vehicleTraverse.Field("magnetTargetPosition").GetValue<Vector3>();

                if (magnetTargetPos == Vector3.zero)
                {
                    logger?.LogInfo("[BetterCruiserSync] CLIENT: Game started, DESYNC DETECTED: Requesting state from host");

                    bool receivedResponse = false;

                    try
                    {
                        cruiser.MagnetCarServerRpc(Vector3.zero, Vector3.zero, (int)GameNetworkManager.Instance.localPlayerController.playerClientId);
                        logger?.LogInfo("[BetterCruiserSync] CLIENT: Sync request sent to host");
                    }
                    catch (Exception e)
                    {
                        logger?.LogError($"[BetterCruiserSync] CLIENT: Failed to send sync request: {e}");
                    }

                    // Wait for response
                    float waitTime = 0f;
                    while (waitTime < 3f)
                    {
                        yield return new WaitForSeconds(0.5f);
                        waitTime += 0.5f;

                        magnetTargetPos = vehicleTraverse.Field("magnetTargetPosition").GetValue<Vector3>();
                        if (magnetTargetPos != Vector3.zero)
                        {
                            logger?.LogInfo("[BetterCruiserSync] CLIENT: Position synced from host!");
                            receivedResponse = true;
                            break;
                        }
                    }

                    // Calculate locally if no response
                    if (!receivedResponse)
                    {
                        logger?.LogInfo("[BetterCruiserSync] CLIENT: No response - calculating position locally");
                        CalculateAndFixCruiserPosition(cruiser, vehicleTraverse);
                    }
                }
            }
        }

        private static IEnumerator RequestSyncFromHost(VehicleController vehicle)
        {
            logger?.LogInfo("[BetterCruiserSync] CLIENT: Requesting sync from host...");

            // Brief wait for network to settle
            yield return new WaitForSeconds(5f);

            // Check if cruiser is magnetized but we don't have position data
            if (vehicle.magnetedToShip)
            {
                Traverse vehicleTraverse = Traverse.Create(vehicle);
                Vector3 magnetTargetPos = vehicleTraverse.Field("magnetTargetPosition").GetValue<Vector3>();

                if (magnetTargetPos == Vector3.zero)
                {
                    logger?.LogInfo("[BetterCruiserSync] CLIENT: DESYNC DETECTED: Requesting state from host");

                    bool receivedResponse = false;

                    // Send ServerRpc to request current state
                    try
                    {
                        // Call the existing MagnetCarServerRpc method directly with dummy parameters
                        // The host will respond with the correct state via ClientRpc
                        vehicle.MagnetCarServerRpc(Vector3.zero, Vector3.zero, (int)GameNetworkManager.Instance.localPlayerController.playerClientId);

                        logger?.LogInfo("[BetterCruiserSync] CLIENT: Sync request sent to host, waiting for response...");
                    }
                    catch (Exception e)
                    {
                        logger?.LogError($"[BetterCruiserSync] CLIENT: Failed to send sync request: {e}");
                    }

                    // Wait for response (check if position got updated)
                    float waitTime = 0f;
                    while (waitTime < 3f)
                    {
                        yield return new WaitForSeconds(0.5f);
                        waitTime += 0.5f;

                        magnetTargetPos = vehicleTraverse.Field("magnetTargetPosition").GetValue<Vector3>();
                        if (magnetTargetPos != Vector3.zero)
                        {
                            logger?.LogInfo("[BetterCruiserSync] CLIENT: Received response from host! Position synced.");
                            receivedResponse = true;
                            break;
                        }
                    }

                    // If no response, calculate position locally (host doesn't have mod)
                    if (!receivedResponse)
                    {
                        logger?.LogInfo("[BetterCruiserSync] CLIENT: No response from host - calculating position locally...");
                        CalculateAndFixCruiserPosition(vehicle, vehicleTraverse);
                    }
                }
                else
                {
                    logger?.LogInfo("[BetterCruiserSync] CLIENT: Cruiser already has position data, no sync needed");
                }
            }
            else
            {
                logger?.LogInfo("[BetterCruiserSync] CLIENT: Cruiser not magnetized, no sync needed");
            }
        }

        private static void CalculateAndFixCruiserPosition(VehicleController vehicle, Traverse vehicleTraverse)
        {
            logger?.LogInfo("[BetterCruiserSync] CLIENT: Starting local position calculation");

            // Get magnet point position in world space
            Vector3 magnetWorldPos = StartOfRound.Instance.magnetPoint.position;

            // Convert to local space relative to elevator
            Vector3 magnetTargetPos = StartOfRound.Instance.elevatorTransform.InverseTransformPoint(magnetWorldPos);

            logger?.LogInfo($"[BetterCruiserSync] CLIENT: Raw magnetTargetPosition from magnet point: {magnetTargetPos}");

            // Add offset on Z axis (forward/backward from ship) - FIXED to -2.0f
            magnetTargetPos.z -= 2.0f; // Move cruiser inward toward ship

            // Keep Y around 2.2-2.5 (slightly above ground)
            magnetTargetPos.y = Mathf.Clamp(magnetTargetPos.y, 2.2f, 2.6f);

            logger?.LogInfo($"[BetterCruiserSync] CLIENT: Adjusted magnetTargetPosition: {magnetTargetPos}");

            // Calculate proper rotation (90 degrees perpendicular to ship)
            Vector3 shipEuler = StartOfRound.Instance.elevatorTransform.eulerAngles;
            float shipYaw = shipEuler.y;
            float targetYaw = Mathf.Round((shipYaw + 90f) / 90f) * 90f;
            float targetPitch = UnityEngine.Random.Range(-1f, 1f);

            Vector3 targetEuler = new Vector3(targetPitch, targetYaw, 0f);
            Quaternion targetRot = Quaternion.Euler(targetEuler);

            logger?.LogInfo($"[BetterCruiserSync] CLIENT: Target rotation: {targetEuler}");

            // Calculate world position
            Vector3 worldTargetPos = StartOfRound.Instance.elevatorTransform.position + magnetTargetPos;

            logger?.LogInfo($"[BetterCruiserSync] CLIENT: World target position: {worldTargetPos}");

            // Set all the fields
            vehicleTraverse.Field("magnetTargetPosition").SetValue(magnetTargetPos);
            vehicleTraverse.Field("magnetTargetRotation").SetValue(targetRot);
            vehicleTraverse.Field("magnetStartPosition").SetValue(worldTargetPos);
            vehicleTraverse.Field("magnetStartRotation").SetValue(targetRot);
            vehicleTraverse.Field("magnetTime").SetValue(1f);
            vehicleTraverse.Field("magnetRotationTime").SetValue(1f);
            vehicleTraverse.Field("finishedMagneting").SetValue(true);

            // Set attachment
            StartOfRound.Instance.isObjectAttachedToMagnet = true;
            StartOfRound.Instance.attachedVehicle = vehicle;

            // Force position and rotation
            vehicle.transform.position = worldTargetPos;
            vehicle.transform.rotation = targetRot;

            if (vehicle.mainRigidbody != null)
            {
                vehicle.mainRigidbody.isKinematic = true;
            }

            // Collect items in truck
            vehicle.CollectItemsInTruck();

            logger?.LogInfo("[BetterCruiserSync] CLIENT: Local calculation complete!");
        }

        // Log when MagnetCarClientRpc is called (debugging)
        [HarmonyPatch(typeof(VehicleController), "MagnetCarClientRpc")]
        [HarmonyPrefix]
        private static void MagnetCarClientRpcPrefix(Vector3 targetPosition, Vector3 targetRotation, int playerWhoSent)
        {
            logger?.LogInfo($"[BetterCruiserSync] MagnetCarClientRpc received! Pos: {targetPosition}, Rot: {targetRotation}, Player: {playerWhoSent}");
        }
    }
}