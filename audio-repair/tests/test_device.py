import contextlib
from importlib.metadata import PackageNotFoundError
import io
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

import torch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from vcrepair import __main__ as worker


class DeviceTests(unittest.TestCase):
    def test_explicit_cpu_prepares_without_torchaudio_even_if_cuda_is_available(self):
        with patch("vcrepair.clarity.Denoiser") as denoiser, patch("vcrepair.sidon.Sidon") as sidon, \
             patch.object(torch.cuda, "is_available", return_value=True), patch.object(torch.cuda, "get_device_name", return_value="test GPU"), \
             patch.object(worker, "version", side_effect=PackageNotFoundError), \
             contextlib.redirect_stdout(io.StringIO()) as output:
            worker.main(["vcrepair", "prepare", "cpu"])
        sidon.assert_called_once_with(device="cpu")
        denoiser.assert_called_once_with(device="cpu")
        self.assertIn('"device": "cpu"', output.getvalue())
        self.assertIn('"dsp": "ready"', output.getvalue())
        self.assertNotIn('"torchaudio"', output.getvalue())

    def test_explicit_cuda_cannot_silently_fall_back_to_cpu(self):
        with patch.object(torch.cuda, "is_available", return_value=False):
            with self.assertRaisesRegex(RuntimeError, "CUDA was selected"):
                worker.main(["vcrepair", "prepare", "cuda"])

    def test_cuda_preparation_executes_a_kernel_and_loads_gpu_model(self):
        with patch("vcrepair.clarity.Denoiser") as denoiser, patch("vcrepair.sidon.Sidon") as sidon, \
             patch("vcrepair.dsp.check") as check, patch.object(torch, "ones") as ones, \
             patch.object(torch.cuda, "is_available", return_value=True), patch.object(torch.cuda, "get_device_name", return_value="test GPU"), \
             contextlib.redirect_stdout(io.StringIO()) as output:
            worker.main(["vcrepair", "prepare", "cuda"])
        ones.assert_called_once_with(1, device="cuda")
        ones.return_value.item.assert_called_once()
        check.assert_called_once_with("cuda")
        sidon.assert_called_once_with(device="cuda")
        denoiser.assert_called_once_with(device="cuda")
        self.assertIn('"device": "cuda"', output.getvalue())


if __name__ == "__main__":
    unittest.main()
