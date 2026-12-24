import contextlib
import io
from pathlib import Path
import sys
import unittest
from unittest.mock import MagicMock, patch

# patch.dict(sys.modules) drops modules first imported inside it; native extensions cannot be loaded twice in one process.
import numpy  # noqa: F401
import soxr  # noqa: F401

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from vcrepair import __main__ as worker


class DeviceTests(unittest.TestCase):
    def audio_mock(self):
        audio = MagicMock(__version__="test")
        audio.functional.resample.return_value.numel.return_value = 16
        return audio

    def test_explicit_cpu_does_not_prepare_gpu_model(self):
        torch = MagicMock(__version__="test")
        torch.cuda.is_available.return_value = True
        torch.cuda.get_device_name.return_value = "test GPU"
        with patch("vcrepair.clarity.Denoiser") as denoiser, patch("vcrepair.sidon.Sidon") as sidon, \
             patch.dict(sys.modules, {"torch": torch, "torchaudio": self.audio_mock()}), \
             contextlib.redirect_stdout(io.StringIO()) as output:
            worker.main(["vcrepair", "prepare", "cpu"])
        sidon.assert_called_once_with(device="cpu")
        denoiser.assert_called_once_with(device="cpu")
        torch.ones.assert_not_called()
        self.assertIn('"device": "cpu"', output.getvalue())

    def test_explicit_cuda_cannot_silently_fall_back_to_cpu(self):
        torch = MagicMock(__version__="test")
        torch.cuda.is_available.return_value = False
        with patch.dict(sys.modules, {"torch": torch}):
            with self.assertRaisesRegex(RuntimeError, "CUDA was selected"):
                worker.main(["vcrepair", "prepare", "cuda"])

    def test_cuda_preparation_executes_a_kernel_and_loads_gpu_model(self):
        torch = MagicMock(__version__="test")
        torch.cuda.is_available.return_value = True
        torch.cuda.get_device_name.return_value = "test GPU"
        with patch("vcrepair.clarity.Denoiser") as denoiser, patch("vcrepair.sidon.Sidon") as sidon, \
             patch.dict(sys.modules, {"torch": torch, "torchaudio": self.audio_mock()}), \
             contextlib.redirect_stdout(io.StringIO()) as output:
            worker.main(["vcrepair", "prepare", "cuda"])
        torch.ones.assert_called_once_with(1, device="cuda")
        torch.ones.return_value.item.assert_called_once()
        sidon.assert_called_once_with(device="cuda")
        denoiser.assert_called_once_with(device="cuda")
        self.assertIn('"device": "cuda"', output.getvalue())


if __name__ == "__main__":
    unittest.main()
