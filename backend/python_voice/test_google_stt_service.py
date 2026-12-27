import unittest
from types import SimpleNamespace
from unittest.mock import Mock, patch

import speech_recognition as sr

import google_stt_service as worker


class VoiceWorkerTests(unittest.TestCase):
    def setUp(self):
        self.listen = Mock()
        self.google = Mock()
        self.stream = Mock()
        self.source = SimpleNamespace(stream=self.stream)
        self.microphone = Mock()
        self.microphone.__enter__ = Mock(return_value=self.source)
        self.microphone.__exit__ = Mock(return_value=False)
        for patcher in (patch.object(sr, "Microphone", return_value=self.microphone),
                        patch.object(sr.Recognizer, "listen", self.listen),
                        patch.object(sr.Recognizer, "recognize_google", self.google)):
            patcher.start()
            self.addCleanup(patcher.stop)

    def test_passes_one_locale_and_releases_capture_before_request(self):
        def recognize(audio, *, language, show_all):
            self.microphone.__exit__.assert_called_once()
            self.assertEqual(language, "hi-IN")
            self.assertTrue(show_all)
            return {"alternative": [{"transcript": "??? ????? ??? ????"}]}

        self.google.side_effect = recognize
        response = worker.recognize_from_mic("hi-IN", 0)
        self.assertTrue(response["success"])
        self.assertEqual(response["text"], "??? ????? ??? ????")

    def test_disconnected_client_releases_capture_and_sends_no_audio(self):
        self.listen.side_effect = lambda source, **kwargs: source.stream.read(1024)
        check = Mock(side_effect=[None, worker.CaptureCancelled()])
        with self.assertRaises(worker.CaptureCancelled):
            worker.recognize_from_mic("en-IN", 0, check)
        self.microphone.__exit__.assert_called_once()
        self.stream.read.assert_not_called()
        self.google.assert_not_called()

    def test_silence_never_sends_audio(self):
        self.listen.side_effect = sr.WaitTimeoutError()
        response = worker.recognize_from_mic("en-US", 0)
        self.assertEqual(response["errorCode"], "no_speech")
        self.google.assert_not_called()

    def test_unexpected_google_payload_never_becomes_a_command(self):
        self.google.return_value = {"unexpected": "example"}
        response = worker.recognize_from_mic("en-US", 0)
        self.assertFalse(response["success"])
        self.assertEqual(response["text"], "")


if __name__ == "__main__":
    unittest.main()
