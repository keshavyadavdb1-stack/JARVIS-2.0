#!/usr/bin/env python3
r"""
JARVIS Google Speech-to-Text Service
Uses Google Web Speech API (same as Chrome) via SpeechRecognition library.
Online recognition via the existing SpeechRecognition package.

Handles PyAudioWPatch (installed as pyaudiowpatch, not pyaudio).
Explicitly selects the real microphone input device (not loopback).

EXEC-004: ADR-004/ADR-033 IPC compliance via Windows Named Pipes.

Usage Modes:
  python google_stt_service.py server   # IPC server mode (default, ADR-004 compliant)
  python google_stt_service.py mic [lang]  # Legacy CLI mode (for debugging)
  python google_stt_service.py test [lang] # Self-test mode

IPC Protocol:
  Named Pipe: \\.\pipe\jarvis_stt_v1
  Request:  {"command": "handshake|transcribe|ping|shutdown", "language": "en-US"}
  Response: {"success": true, "text": "...", "confidence": 0.92, "error": null}
"""

import sys
import json
import time  # For retry delays in named pipe creation
import atexit  # For graceful cleanup on exit
import signal  # For signal handling
import os
import threading

# ── Windows Named Pipe IPC Support (ADR-033) ────────────────────────────────
try:
    import win32pipe
    import win32file
    import pywintypes
    NAMED_PIPE_AVAILABLE = True
except ImportError as e:
    print(f"WARNING: pywin32 not installed — IPC server mode unavailable: {e}", file=sys.stderr, flush=True)
    NAMED_PIPE_AVAILABLE = False

# IPC Configuration
PIPE_NAME = r'\\.\pipe\jarvis_stt_v1'
SERVER_VERSION = '1.1'  # FIX-005 (REVIEW ITERATION 2): Bumped to 1.1 for device coordination support

# Named pipe creation retry configuration (handles rapid restarts)
MAX_PIPE_CREATE_RETRIES = 10  # FIX 5: Increased from 6 for better Windows cleanup tolerance
PIPE_CREATE_RETRY_BASE_DELAY = 1.0  # FIX 5: Increased from 0.5s to 1s for more reliable backoff

# ── CRITICAL: Register pyaudiowpatch as 'pyaudio' in sys.modules BEFORE
# importing speech_recognition. The SpeechRecognition library's Microphone
# class calls `import pyaudio` by name inside get_pyaudio(). Injecting here
# ensures that import resolves to pyaudiowpatch transparently.
try:
    import pyaudiowpatch as _pawp
    sys.modules["pyaudio"] = _pawp
except ImportError as e:
    print(f"PYAUDIO_INJECT_ERROR: {e}", file=sys.stderr, flush=True)

def find_mic_device_index():
    """
    Find the Windows default recording device.
    CRITICAL: Must match the device that Windows Speech Recognition uses.
    
    Strategy:
    1. Try to detect Windows default recording device by name matching
    2. Fallback: Use PyAudio default host API's default input device
    3. Last resort: First non-loopback mic found
    
    Returns None to use system default if detection fails.
    """
    try:
        import pyaudiowpatch as pyaudio
        p = pyaudio.PyAudio()
        
        # ── STEP 1: Try to use PyAudio's default input device ───────────
        # This SHOULD match Windows default, but PyAudioWPatch may override it
        try:
            default_info = p.get_default_input_device_info()
            default_idx = default_info.get("index")
            default_name = default_info.get("name", "")
            
            # Validate: skip if it's a loopback or output-only device
            channels = default_info.get("maxInputChannels", 0)
            name_lower = default_name.lower()
            
            if channels > 0 and "loopback" not in name_lower:
                p.terminate()
                print(f"MIC_DEVICE: idx={default_idx} name={default_name} (Windows default)", 
                      file=sys.stderr, flush=True)
                return default_idx
            else:
                print(f"MIC_DEFAULT_INVALID: {default_name} (loopback or no input channels)",
                      file=sys.stderr, flush=True)
        except Exception as e:
            print(f"MIC_DEFAULT_DETECTION_FAILED: {e}", file=sys.stderr, flush=True)
        
        # ── STEP 2: Fallback — search for first valid microphone ───────
        best_idx  = None
        best_name = ""
        for i in range(p.get_device_count()):
            info = p.get_device_info_by_index(i)
            name = info.get("name", "").lower()
            channels = info.get("maxInputChannels", 0)
            if channels < 1:
                continue
            # Skip loopback devices (PyAudioWPatch adds these)
            if "loopback" in name:
                continue
            # Skip Sound Mapper and Primary Sound Capture (generic aliases)
            if "sound mapper" in name or "primary sound" in name:
                continue
            # Prefer real mic names
            best_idx  = i
            best_name = info.get("name", "")
            # Stop at first non-generic mic
            if "microphone" in name or "mic" in name or "array" in name:
                break
        
        p.terminate()
        
        if best_idx is not None:
            print(f"MIC_DEVICE: idx={best_idx} name={best_name} (fallback search)", 
                  file=sys.stderr, flush=True)
        else:
            print(f"MIC_DEVICE: idx=None (using system default)", file=sys.stderr, flush=True)
        
        return best_idx
    except Exception as e:
        print(f"MIC_ENUM_ERROR: {e}", file=sys.stderr, flush=True)
        return None


def find_device_by_name(target_device_name: str):
    """
    FIX-002 (REVIEW ITERATION 3): Find PyAudio device index matching Windows Speech Recognition device name.
    
    CRITICAL REQUIREMENT (ADR-031 § Pipeline Coordination):
    Wake word detector and STT service MUST use the same physical microphone.
    Windows Speech Recognition uses SetInputToDefaultAudioDevice() which selects the Windows default recording device.
    PyAudio must select the exact same device.
    
    Strategy:
    1. PRIMARY PATH: "Windows Default Recording Device" → Use PyAudio's default input device
       This is the main path since C# always passes this value (WindowsWakeWordDetector.cs:72)
    2. FALLBACK PATH: If default detection fails, use find_mic_device_index() heuristic
    
    Returns: device index or None (use system default)
    
    REVIEW ITERATION 3 CHANGES:
    - Removed keyword matching (unreliable for "Microsoft Sound Mapper", "High Definition Audio", etc.)
    - Enhanced logging with ✓/✗/⚠ symbols for clear diagnosis
    - Added host API info to log output for debugging device enumeration issues
    """
    try:
        import pyaudiowpatch as pyaudio
        p = pyaudio.PyAudio()
        
        print(f"[Device Coordination] C# requested device: '{target_device_name}'", file=sys.stderr, flush=True)
        
        # PRIMARY PATH: "Windows Default Recording Device" → PyAudio default
        # This matches the C# behavior: SetInputToDefaultAudioDevice()
        if target_device_name and "default" in target_device_name.lower():
            try:
                default_info = p.get_default_input_device_info()
                default_idx = default_info.get("index")
                default_name = default_info.get("name", "")
                channels = default_info.get("maxInputChannels", 0)
                host_api = default_info.get("hostApi", -1)
                
                print(f"[Device Coordination] PyAudio default: idx={default_idx} name='{default_name}' channels={channels} hostApi={host_api}", 
                      file=sys.stderr, flush=True)
                
                if channels > 0 and "loopback" not in default_name.lower():
                    p.terminate()
                    print(f"[Device Coordination] ✓ Using default device (matches Windows SR default)", 
                          file=sys.stderr, flush=True)
                    return default_idx
                else:
                    print(f"[Device Coordination] ✗ Default device invalid (loopback or no input channels)", 
                          file=sys.stderr, flush=True)
            except Exception as e:
                print(f"[Device Coordination] ✗ Default device query failed: {e}", file=sys.stderr, flush=True)
        
        # FALLBACK PATH: Use heuristic device detection
        # This happens if:
        # - C# didn't pass "Windows Default Recording Device" (shouldn't happen in current impl)
        # - PyAudio default device query failed (hardware/driver issue)
        print(f"[Device Coordination] Falling back to heuristic device detection", 
              file=sys.stderr, flush=True)
        p.terminate()
        fallback_idx = find_mic_device_index()
        
        if fallback_idx is not None:
            print(f"[Device Coordination] ⚠ Using fallback device idx={fallback_idx} (may not match Windows SR)", 
                  file=sys.stderr, flush=True)
        else:
            print(f"[Device Coordination] ⚠ No fallback device found - using system default (device mismatch likely)", 
                  file=sys.stderr, flush=True)
        
        return fallback_idx
        
    except Exception as e:
        print(f"[Device Coordination] ✗ Error: {e} - falling back to default detection", file=sys.stderr, flush=True)
        return find_mic_device_index()


class CaptureCancelled(Exception):
    pass


class PipeCheckedStream:
    def __init__(self, stream, check_client):
        self.stream = stream
        self.check_client = check_client

    def read(self, size):
        self.check_client()
        return self.stream.read(size)

    def close(self):
        self.stream.close()


def recognize_from_mic(language: str = "en-US", mic_index: int = None, check_client=lambda: None) -> dict:
    """Capture one utterance in memory, then send it once to Google."""
    import speech_recognition as sr

    def failure(code):
        return {"success": False, "text": "", "confidence": 0.0,
                "language": language, "errorCode": code}

    recognizer = sr.Recognizer()
    recognizer.energy_threshold = 400
    recognizer.dynamic_energy_threshold = True
    recognizer.pause_threshold = 1.0
    recognizer.phrase_threshold = 0.3
    recognizer.non_speaking_duration = 0.5
    recognizer.operation_timeout = 6.0

    try:
        check_client()
        if mic_index is None:
            mic_index = find_mic_device_index()

        with sr.Microphone(device_index=mic_index, sample_rate=16000) as source:
            source.stream = PipeCheckedStream(source.stream, check_client)
            print("LISTENING", file=sys.stderr, flush=True)
            # A user may speak as soon as the orb shows Listening. Dynamic thresholding
            # during listen handles background levels without discarding initial speech.
            audio = recognizer.listen(source, timeout=10, phrase_time_limit=12)
    except CaptureCancelled:
        raise
    except sr.WaitTimeoutError:
        return failure("no_speech")
    except (OSError, AssertionError, ValueError):
        return failure("microphone")

    check_client()
    print("PROCESSING", file=sys.stderr, flush=True)
    try:
        result = recognizer.recognize_google(audio, language=language, show_all=True)
    except sr.UnknownValueError:
        return failure("unrecognized")
    except TimeoutError:
        return failure("timeout")
    except (sr.RequestError, OSError):
        return failure("provider")

    alternatives = result.get("alternative", []) if isinstance(result, dict) else []
    best_alternative = alternatives[0] if alternatives else {}
    text = best_alternative.get("transcript")
    if not isinstance(text, str) or not text.strip():
        return failure("unrecognized")

    return {"success": True, "text": text.strip(),
            "confidence": best_alternative.get("confidence"), "language": language}


def create_named_pipe_with_retry():
    """
    Create named pipe with retry logic for transient ERROR_PIPE_BUSY (231).
    
    Windows doesn't release pipe handles immediately after process termination.
    This function retries with exponential backoff to handle rapid restarts.
    
    FIX 3: Enhanced retry logic with check for existing pipe before creation.
    
    EXEC-004: Fixes "pipe busy" issue discovered in Phase 3 testing.
    
    Returns:
        pipe handle on success
    
    Raises:
        SystemExit(1) on permanent failure or max retries exceeded
    """
    # FIX 3: Check if pipe already exists and is held by another process
    # This provides fail-fast behavior rather than waiting through all retries
    try:
        # Try to open existing pipe in client mode as a quick test
        test_handle = win32file.CreateFile(
            PIPE_NAME,
            win32file.GENERIC_READ | win32file.GENERIC_WRITE,
            0,
            None,
            win32file.OPEN_EXISTING,
            0,
            None
        )
        # If we got here, pipe exists and we connected - another instance is running
        win32file.CloseHandle(test_handle)
        print(f"[STT-IPC] FATAL: Named pipe already exists and is active - another STT service instance may be running", 
              file=sys.stderr, flush=True)
        print(f"[STT-IPC] Kill orphaned python.exe processes running google_stt_service.py and retry", 
              file=sys.stderr, flush=True)
        sys.exit(1)
    except pywintypes.error as e:
        # ERROR_FILE_NOT_FOUND (2) = pipe doesn't exist (good, we can create it)
        # ERROR_PIPE_BUSY (231) = pipe exists but no server listening (transitional state)
        error_code = e.winerror if hasattr(e, 'winerror') else None
        if error_code not in (2, 231):
            # Unexpected error during test
            print(f"[STT-IPC] Warning: Pipe existence check failed with error {error_code}: {e}", 
                  file=sys.stderr, flush=True)
    
    for attempt in range(1, MAX_PIPE_CREATE_RETRIES + 1):
        try:
            pipe = win32pipe.CreateNamedPipe(
                PIPE_NAME,
                win32pipe.PIPE_ACCESS_DUPLEX,
                win32pipe.PIPE_TYPE_MESSAGE | win32pipe.PIPE_READMODE_MESSAGE | win32pipe.PIPE_WAIT,
                1,      # maxInstances
                65536,  # outBufferSize
                65536,  # inBufferSize
                0,      # defaultTimeOut (use blocking mode)
                None    # securityAttributes (default: current user only)
            )
            
            if attempt > 1:
                print(f"[STT-IPC] Pipe created successfully on attempt {attempt}", file=sys.stderr, flush=True)
            
            return pipe
            
        except pywintypes.error as e:
            error_code = e.winerror if hasattr(e, 'winerror') else None
            error_msg = str(e)
            
            # ERROR_PIPE_BUSY = 231 (transient - Windows hasn't released handle yet)
            if error_code == 231 and attempt < MAX_PIPE_CREATE_RETRIES:
                delay = PIPE_CREATE_RETRY_BASE_DELAY * (2 ** (attempt - 1))
                print(f"[STT-IPC] Pipe busy (error 231), retrying in {delay:.1f}s (attempt {attempt}/{MAX_PIPE_CREATE_RETRIES})", 
                      file=sys.stderr, flush=True)
                time.sleep(delay)
                continue
            
            # Permanent error or max retries exceeded
            if error_code == 231:
                print(f"[STT-IPC] FATAL: Pipe busy after {attempt} attempts - another process may be holding the pipe", 
                      file=sys.stderr, flush=True)
            elif error_code == 5:
                print(f"[STT-IPC] FATAL: Access denied (error 5) - try running as administrator", 
                      file=sys.stderr, flush=True)
            else:
                print(f"[STT-IPC] FATAL: Cannot create named pipe (error {error_code}): {error_msg}", 
                      file=sys.stderr, flush=True)
            
            sys.exit(1)


def run_pipe_server():
    r"""
    Named pipe server loop (ADR-033 authenticated local IPC).
    Listens on \\.\pipe\jarvis_stt_v1, processes JSON requests, returns JSON responses.
    Runs as long-lived background service (ADR-004 isolated worker).
    
    Phase 1 enhancements:
    - Proper exception handling to prevent crashes on request errors
    - Graceful cleanup on exit via atexit handler
    - Extended retry backoff (6 attempts: 0.5s to 16s)
    """
    print(f"[STT-IPC] Starting named pipe server: {PIPE_NAME}", file=sys.stderr, flush=True)
    print(f"[STT-IPC] Server version: {SERVER_VERSION}", file=sys.stderr, flush=True)
    
    # Track active pipe handle for cleanup
    current_pipe_handle = None
    
    def cleanup_on_exit():
        """Ensure pipe handle is closed on exit"""
        nonlocal current_pipe_handle
        if current_pipe_handle is not None:
            try:
                print("[STT-IPC] Cleaning up pipe handle on exit...", file=sys.stderr, flush=True)
                win32pipe.DisconnectNamedPipe(current_pipe_handle)
                win32file.CloseHandle(current_pipe_handle)
                current_pipe_handle = None
            except Exception as e:
                print(f"[STT-IPC] Cleanup error (non-fatal): {e}", file=sys.stderr, flush=True)
    
    # Register cleanup handler
    atexit.register(cleanup_on_exit)
    
    def signal_handler(sig, frame):
        """Handle SIGTERM/SIGINT gracefully"""
        print(f"[STT-IPC] Received signal {sig}, shutting down gracefully...", file=sys.stderr, flush=True)
        cleanup_on_exit()
        sys.exit(0)
    
    # Register signal handlers
    signal.signal(signal.SIGTERM, signal_handler)
    signal.signal(signal.SIGINT, signal_handler)
    
    # Find microphone once at startup (avoid repeated enumeration)
    mic_index = find_mic_device_index()
    print(f"[STT-IPC] Microphone device index: {mic_index}", file=sys.stderr, flush=True)
    
    while True:
        # Create named pipe (server side) with retry logic for rapid restarts
        pipe = create_named_pipe_with_retry()
        current_pipe_handle = pipe  # Track for cleanup
        
        print("[STT-IPC] Waiting for client connection...", file=sys.stderr, flush=True)
        
        try:
            # Block until client connects
            win32pipe.ConnectNamedPipe(pipe, None)
            print("[STT-IPC] Client connected", file=sys.stderr, flush=True)
        except pywintypes.error as e:
            print(f"[STT-IPC] Connection error: {e}", file=sys.stderr, flush=True)
            win32file.CloseHandle(pipe)
            current_pipe_handle = None
            continue
        
        # Process requests from this client
        shutdown_requested = False
        try:
            while True:
                # Read request (blocking)
                try:
                    result, data = win32file.ReadFile(pipe, 64 * 1024)
                    if result != 0:
                        print(f"[STT-IPC] ReadFile error code: {result}", file=sys.stderr, flush=True)
                        break
                except pywintypes.error as e:
                    print(f"[STT-IPC] Pipe read error: {e}", file=sys.stderr, flush=True)
                    break
                
                # Parse JSON request
                try:
                    request_json = data.decode('utf-8')
                    request = json.loads(request_json)
                except (UnicodeDecodeError, json.JSONDecodeError) as e:
                    error_response = {
                        "success": False,
                        "error": f"Invalid JSON request: {e}",
                        "text": "",
                        "confidence": 0.0
                    }
                    response_json = json.dumps(error_response) + '\n'
                    win32file.WriteFile(pipe, response_json.encode('utf-8'))
                    continue
                
                print(f"[STT-IPC] Request: {request.get('command', 'unknown')}", file=sys.stderr, flush=True)
                
                # Dispatch request with exception safety (PHASE-1 FIX: Prevent service crashes)
                try:
                    def check_client():
                        try:
                            win32pipe.PeekNamedPipe(pipe, 0)
                        except pywintypes.error as error:
                            if error.winerror in (109, 232, 233):
                                raise CaptureCancelled() from error
                            raise

                    response = handle_request(request, mic_index, check_client)
                except CaptureCancelled:
                    break
                except Exception as request_error:
                    # CRITICAL: Do NOT crash the server on request handler errors
                    # Log the error and return a failure response
                    print(f"[STT-IPC] ERROR in request handler: {type(request_error).__name__}: {request_error}", 
                          file=sys.stderr, flush=True)
                    import traceback
                    traceback.print_exc(file=sys.stderr)
                    
                    response = {
                        "success": False,
                        "error": f"Request processing error: {type(request_error).__name__}: {str(request_error)}",
                        "text": "",
                        "confidence": 0.0
                    }
                
                # Send response (add newline for StreamReader.ReadLine() compatibility)
                response_json = json.dumps(response) + '\n'
                response_bytes = response_json.encode('utf-8')
                try:
                    win32file.WriteFile(pipe, response_bytes)
                    print(f"[STT-IPC] Response sent: {len(response_bytes)} bytes", file=sys.stderr, flush=True)
                except pywintypes.error as e:
                    print(f"[STT-IPC] Pipe write error: {e}", file=sys.stderr, flush=True)
                    break
                
                # Check for shutdown command
                if request.get('command') == 'shutdown':
                    shutdown_requested = True
                    print("[STT-IPC] Shutdown requested — exiting server loop", file=sys.stderr, flush=True)
                    break
        
        except Exception as e:
            print(f"[STT-IPC] Unexpected error in client processing loop: {e}", file=sys.stderr, flush=True)
            import traceback
            traceback.print_exc(file=sys.stderr)
        
        finally:
            # Close this client connection
            try:
                win32pipe.DisconnectNamedPipe(pipe)
            except:
                pass  # Best effort disconnect
            win32file.CloseHandle(pipe)
            current_pipe_handle = None
            print("[STT-IPC] Client disconnected", file=sys.stderr, flush=True)
        
        # Exit server if shutdown was requested
        if shutdown_requested:
            print("[STT-IPC] Server stopped", file=sys.stderr, flush=True)
            break


def handle_request(request: dict, mic_index: int, check_client=lambda: None) -> dict:
    """
    Handle a single IPC request.
    
    ADR-033 protocol commands:
      - handshake: Version negotiation
      - transcribe: STT operation
      - ping: Health check
      - shutdown: Graceful exit
    
    Args:
        request: JSON request dict with "command" field
        mic_index: Microphone device index (pre-resolved at startup, fallback only)
    
    Returns:
        JSON response dict with "success", "text", "confidence", "error"
    """
    cmd = request.get('command')
    
    if cmd == 'handshake':
        return {
            'success': True,
            'serverVersion': SERVER_VERSION,
            'text': '',
            'confidence': 0.0,
            'error': None
        }
    
    elif cmd == 'transcribe':
        lang = request.get('language', 'en-US')
        device_name = request.get('deviceName')  # FIX-002: Accept device name from C#
        
        # FIX-002 (REVIEW ITERATION 2): Actually use device name for coordination
        # If device name provided by C# wake word detector, match it to PyAudio device
        selected_mic_index = mic_index  # Default to startup-detected device
        
        if device_name:
            print(f"[STT-IPC] Device name from wake word detector: {device_name}", file=sys.stderr, flush=True)
            matched_index = find_device_by_name(device_name)
            if matched_index is not None:
                selected_mic_index = matched_index
                print(f"[STT-IPC] Using coordinated device index: {selected_mic_index}", file=sys.stderr, flush=True)
            else:
                print(f"[STT-IPC] Device matching failed, using default: {selected_mic_index}", file=sys.stderr, flush=True)
        
        return recognize_from_mic(lang, selected_mic_index, check_client)
    
    elif cmd == 'ping':
        return {
            'success': True,
            'pong': True,
            'text': '',
            'confidence': 0.0,
            'error': None
        }
    
    elif cmd == 'shutdown':
        return {
            'success': True,
            'message': 'Shutting down',
            'text': '',
            'confidence': 0.0,
            'error': None
        }
    
    else:
        return {
            'success': False,
            'error': f'Unknown command: {cmd}',
            'text': '',
            'confidence': 0.0
        }


def exit_with_parent():
    """End this process when JARVIS does, even if JARVIS was killed: its end of stdin closes."""
    def wait():
        try:
            while os.read(0, 1024):
                pass
        except OSError:
            pass
        os._exit(0)
    threading.Thread(target=wait, daemon=True).start()


def main():
    mode     = sys.argv[1] if len(sys.argv) > 1 else "server"  # Default: server mode
    language = sys.argv[2] if len(sys.argv) > 2 else "en-US"

    if mode == "server":
        if not NAMED_PIPE_AVAILABLE:
            print("ERROR: Cannot start IPC server — pywin32 not installed", file=sys.stderr, flush=True)
            print("Install with: pip install pywin32", file=sys.stderr, flush=True)
            sys.exit(1)
        if os.environ.get("JARVIS_STT_EXIT_WITH_PARENT") == "1":
            exit_with_parent()
        run_pipe_server()
        sys.exit(0)  # Exit after server stops (no result to print)
    elif mode == "test":
        # Quick self-test: just check imports work
        try:
            import pyaudiowpatch
            import speech_recognition
            mic_idx = find_mic_device_index()
            result = {"success": True, "text": "test_ok",
                      "confidence": 1.0, "language": language,
                      "error": None, "mic_index": mic_idx}
        except Exception as e:
            result = {"success": False, "text": "", "confidence": 0.0,
                      "language": language, "error": str(e)}
    elif mode == "mic":
        result = recognize_from_mic(language)
    else:
        result = {"success": False, "text": "", "confidence": 0.0,
                  "language": language, "error": f"Unknown mode: {mode}"}

    print(json.dumps(result), flush=True)


if __name__ == "__main__":
    main()
