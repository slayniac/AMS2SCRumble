using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;

namespace AMS2SCRumble;

/// <summary>
/// Binary layout of the Project CARS 2 shared memory ("$pcars2$"), as exposed by Automobilista 2.
/// Only the prefix up to mHandBrake is declared; it has been stable from version 9 (PCARS2) through
/// the AMS2 versions (v10+ only appends fields). C++ bools are declared as bytes so the struct stays
/// blittable and follows MSVC's natural alignment exactly.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct PCars2SharedMemory
{
    public const int ParticipantInfoSize = 100; // bool + char[64] + float[3] + float + 3*uint + int (with padding)
    public const int ParticipantsMax = 64;

    public uint mVersion;
    public uint mBuildVersionNumber;
    public uint mGameState;
    public uint mSessionState;
    public uint mRaceState;
    public int mViewedParticipantIndex;
    public int mNumParticipants;
    public fixed byte mParticipantInfo[ParticipantInfoSize * ParticipantsMax];

    public float mUnfilteredThrottle;
    public float mUnfilteredBrake;
    public float mUnfilteredSteering;
    public float mUnfilteredClutch;

    public fixed byte mCarName[64];
    public fixed byte mCarClassName[64];
    public uint mLapsInEvent;
    public fixed byte mTrackLocation[64];
    public fixed byte mTrackVariation[64];
    public float mTrackLength;
    public int mNumSectors;
    public byte mLapInvalidated;

    // mBestLapTime .. mWorldFastestSector3Time (21 floats, unused here)
    public fixed float mTimings[21];

    public uint mHighestFlagColour;
    public uint mHighestFlagReason;
    public uint mPitMode;
    public uint mPitSchedule;

    public uint mCarFlags;
    public float mOilTempCelsius;
    public float mOilPressureKPa;
    public float mWaterTempCelsius;
    public float mWaterPressureKPa;
    public float mFuelPressureKPa;
    public float mFuelLevel;
    public float mFuelCapacity;
    public float mSpeed;
    public float mRpm;
    public float mMaxRPM;
    public float mBrake;
    public float mThrottle;
    public float mClutch;
    public float mSteering;
    public int mGear;
    public int mNumGears;
    public float mOdometerKM;
    public byte mAntiLockActive;
    public int mLastOpponentCollisionIndex;
    public float mLastOpponentCollisionMagnitude;
    public byte mBoostActive;
    public float mBoostAmount;

    public fixed float mOrientation[3];
    public fixed float mLocalVelocity[3];
    public fixed float mWorldVelocity[3];
    public fixed float mAngularVelocity[3];
    public fixed float mLocalAcceleration[3];
    public fixed float mWorldAcceleration[3];
    public fixed float mExtentsCentre[3];

    public fixed uint mTyreFlags[4];
    public fixed uint mTerrain[4];
    public fixed float mTyreY[4];
    public fixed float mTyreRPS[4];
    public fixed float mTyreSlipSpeed[4];
    public fixed float mTyreTemp[4];
    public fixed float mTyreGrip[4];
    public fixed float mTyreHeightAboveGround[4];
    public fixed float mTyreLateralStiffness[4];
    public fixed float mTyreWear[4];
    public fixed float mBrakeDamage[4];
    public fixed float mSuspensionDamage[4];
    public fixed float mBrakeTempCelsius[4];
    public fixed float mTyreTreadTemp[4];
    public fixed float mTyreLayerTemp[4];
    public fixed float mTyreCarcassTemp[4];
    public fixed float mTyreRimTemp[4];
    public fixed float mTyreInternalAirTemp[4];

    public uint mCrashState;
    public float mAeroDamage;
    public float mEngineDamage;

    public float mAmbientTemperature;
    public float mTrackTemperature;
    public float mRainDensity;
    public float mWindSpeed;
    public float mWindDirectionX;
    public float mWindDirectionY;
    public float mCloudBrightness;

    public uint mSequenceNumber;
    public fixed float mWheelLocalPositionY[4];
    public fixed float mSuspensionTravel[4];
    public fixed float mSuspensionVelocity[4];
    public fixed float mAirPressure[4];
    public float mEngineSpeed;
    public float mEngineTorque;
    public fixed float mWings[2];
    public float mHandBrake;
}

public static class GameStates
{
    public const uint Exited = 0, FrontEnd = 1, Playing = 2, Paused = 3, InMenuTimeTicking = 4,
        Restarting = 5, Replay = 6, FrontEndReplay = 7;

    public static string Name(uint s) => s switch
    {
        Exited => "Exited", FrontEnd => "Main menu", Playing => "Driving", Paused => "Paused",
        InMenuTimeTicking => "In menu", Restarting => "Restarting", Replay => "Replay",
        FrontEndReplay => "Replay", _ => $"State {s}"
    };
}

public static class Terrain
{
    public static bool IsKerb(uint t) => t is 10 /*RUMBLE_STRIPS*/ or 25 /*EXIT_RUMBLE_STRIPS*/
        or 40 /*B1RUMBLES*/ or 41 /*B2RUMBLES*/ or 47 /*ILLEGAL_STRIP*/;

    /// <summary>
    /// Off-track surfaces. Deliberately excludes surfaces that are part of the track itself, e.g.
    /// MARBLES (rubber/grit just off the racing line), cobbles, damaged road and train-track
    /// crossings: their bumps already come through the suspension (road texture).
    /// </summary>
    public static bool IsRough(uint t) => t is 6 /*GRASSY_BERMS*/ or 7 /*GRASS*/ or 8 /*GRAVEL*/
        or 9 /*BUMPY_GRAVEL*/ or 15 /*SAND*/ or 16 /*BUMPY_SAND*/ or 17 /*DIRT*/ or 18 /*BUMPY_DIRT*/
        or 19 /*DIRT_ROAD*/ or 20 /*BUMPY_DIRT_ROAD*/ or 22 /*DIRT_BANK*/ or 24 /*DRY_VERGE*/ or 26 /*GRASSCRETE*/
        or 27 /*LONG_GRASS*/ or 28 /*SLOPE_GRASS*/ or 30 /*SAND_ROAD*/ or 33 /*SNOWHALF*/
        or 34 /*SNOWFULL*/ or 42 /*ROUGH_SAND_MEDIUM*/ or 43 /*ROUGH_SAND_HEAVY*/;

    private static readonly string[] Names =
    {
        "Road", "Low grip road", "Bumpy road", "Bumpy road", "Bumpy road", "Marbles", "Grassy berm", "Grass",
        "Gravel", "Bumpy gravel", "Rumble strip", "Drain", "Tyre wall", "Cement wall", "Guardrail", "Sand",
        "Bumpy sand", "Dirt", "Bumpy dirt", "Dirt road", "Bumpy dirt road", "Pavement", "Dirt bank", "Wood",
        "Dry verge", "Exit rumble strip", "Grasscrete", "Long grass", "Slope grass", "Cobbles", "Sand road",
        "Baked clay", "Astroturf", "Snow", "Snow", "Damaged road", "Train track", "Bumpy cobbles", "Aries",
        "Orion", "Rumble strip", "Rumble strip", "Rough sand", "Rough sand", "Snow wall", "Ice road",
        "Runoff road", "Illegal strip", "Paint", "Paint (illegal)", "Rally tarmac"
    };

    public static string Name(uint t) => t < Names.Length ? Names[t] : $"#{t}";
}

/// <summary>Managed snapshot of the telemetry fields the haptics use.</summary>
public sealed class Telemetry
{
    public uint Version, GameState, Sequence;
    public string CarName = "";
    public float Speed, Rpm, MaxRpm, Throttle, Brake, Steering;
    public int Gear;
    public bool AbsActive;
    public readonly float[] LocalVelocity = new float[3];
    public readonly float[] LocalAcceleration = new float[3];
    public readonly uint[] TyreFlags = new uint[4];
    public readonly uint[] Terrain = new uint[4];
    public readonly float[] TyreRps = new float[4];
    public readonly float[] SuspensionVelocity = new float[4];
    public readonly float[] SuspensionTravel = new float[4];
}

/// <summary>Opens and reads the "$pcars2$" memory-mapped file, with torn-read protection.</summary>
public sealed class TelemetryReader : IDisposable
{
    private const string MapName = "$pcars2$";
    private static readonly long SequenceOffset =
        Marshal.OffsetOf<PCars2SharedMemory>(nameof(PCars2SharedMemory.mSequenceNumber)).ToInt64();

    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _view;
    private DateTime _nextOpenAttempt = DateTime.MinValue;
    private uint _lastSequence;
    private DateTime _lastSequenceChange = DateTime.UtcNow;
    private readonly byte[] _carNameBytes = new byte[64];

    public bool IsOpen => _view != null;

    /// <summary>True while the game keeps updating the data (sequence number advances).</summary>
    public bool IsFresh { get; private set; }

    public bool TryRead(Telemetry t)
    {
        if (_view == null && !TryOpen()) return false;

        PCars2SharedMemory s = default;
        try
        {
            bool ok = false;
            for (int attempt = 0; attempt < 8 && !ok; attempt++)
            {
                uint before = _view!.ReadUInt32(SequenceOffset);
                if ((before & 1) != 0) { Thread.SpinWait(64); continue; } // game is mid-write
                _view.Read(0, out s);
                ok = s.mSequenceNumber == before;
            }
            if (!ok) _view!.Read(0, out s); // accept a possibly torn frame rather than stalling
        }
        catch (Exception)
        {
            Close();
            return false;
        }

        var now = DateTime.UtcNow;
        if (s.mSequenceNumber != _lastSequence)
        {
            _lastSequence = s.mSequenceNumber;
            _lastSequenceChange = now;
        }
        IsFresh = (now - _lastSequenceChange).TotalSeconds < 2.0;
        if (!IsFresh && (now - _lastSequenceChange).TotalSeconds > 5.0)
        {
            // The game probably quit; drop our handle so a restarted game can be picked up.
            Close();
            return false;
        }

        Fill(t, ref s);
        return true;
    }

    private unsafe void Fill(Telemetry t, ref PCars2SharedMemory s)
    {
        t.Version = s.mVersion;
        t.GameState = s.mGameState;
        t.Sequence = s.mSequenceNumber;
        t.Speed = s.mSpeed;
        t.Rpm = s.mRpm;
        t.MaxRpm = s.mMaxRPM;
        t.Throttle = s.mThrottle;
        t.Brake = s.mBrake;
        t.Steering = s.mSteering;
        t.Gear = s.mGear;
        t.AbsActive = s.mAntiLockActive != 0;
        for (int i = 0; i < 3; i++)
        {
            t.LocalVelocity[i] = s.mLocalVelocity[i];
            t.LocalAcceleration[i] = s.mLocalAcceleration[i];
        }
        for (int i = 0; i < 4; i++)
        {
            t.TyreFlags[i] = s.mTyreFlags[i];
            t.Terrain[i] = s.mTerrain[i];
            t.TyreRps[i] = s.mTyreRPS[i];
            t.SuspensionVelocity[i] = s.mSuspensionVelocity[i];
            t.SuspensionTravel[i] = s.mSuspensionTravel[i];
        }

        // Only re-decode the car name when its bytes change.
        bool changed = false;
        for (int i = 0; i < 64; i++)
        {
            byte b = s.mCarName[i];
            if (_carNameBytes[i] != b) { _carNameBytes[i] = b; changed = true; }
        }
        if (changed)
        {
            int len = Array.IndexOf(_carNameBytes, (byte)0);
            t.CarName = Encoding.UTF8.GetString(_carNameBytes, 0, len < 0 ? 64 : len);
        }
    }

    private bool TryOpen()
    {
        if (DateTime.UtcNow < _nextOpenAttempt) return false;
        _nextOpenAttempt = DateTime.UtcNow.AddSeconds(1);
        try
        {
            _mmf = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.Read);
            _view = _mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            _lastSequenceChange = DateTime.UtcNow;
            return true;
        }
        catch (Exception)
        {
            Close();
            return false;
        }
    }

    private void Close()
    {
        _view?.Dispose();
        _mmf?.Dispose();
        _view = null;
        _mmf = null;
        IsFresh = false;
    }

    public void Dispose() => Close();
}
