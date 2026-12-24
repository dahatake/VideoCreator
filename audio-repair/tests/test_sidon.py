from pathlib import Path
import contextlib
import io
import sys
import unittest
from unittest.mock import MagicMock, patch

from huggingface_hub.errors import EntryNotFoundError

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from vcrepair import sidon


class DownloadTests(unittest.TestCase):
    def test_interrupted_model_download_is_retried(self):
        fetch = MagicMock(side_effect=[RuntimeError("CAS Client Error"), OSError("reset"), "model.pt"])
        with patch.object(sidon.time, "sleep") as sleep, contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(sidon._download(fetch, "repo", "model.pt"), "model.pt")
        self.assertEqual(fetch.call_count, 3)
        self.assertEqual([c.args[0] for c in sleep.call_args_list], [5.0, 10.0])

    def test_persistent_failure_and_missing_files_are_reported(self):
        with patch.object(sidon.time, "sleep"), contextlib.redirect_stderr(io.StringIO()):
            with self.assertRaises(RuntimeError):
                sidon._download(MagicMock(side_effect=RuntimeError("down")), "repo", attempts=3)
            missing = MagicMock(side_effect=EntryNotFoundError("missing"))
            with self.assertRaises(EntryNotFoundError):
                sidon._download(missing, "repo")
        self.assertEqual(missing.call_count, 1)

    def test_cached_models_load_without_the_hub(self):
        fetch = MagicMock(return_value="cached.pt")
        self.assertEqual(sidon._cached(fetch, "repo", "model.pt"), "cached.pt")
        fetch.assert_called_once_with("repo", "model.pt", local_files_only=True)

    def test_missing_cache_entries_are_downloaded(self):
        fetch = MagicMock(side_effect=[OSError("not cached"), "model.pt"])
        self.assertEqual(sidon._cached(fetch, "repo", "model.pt"), "model.pt")
        self.assertEqual(fetch.call_args_list[1].kwargs, {})


if __name__ == "__main__":
    unittest.main()
