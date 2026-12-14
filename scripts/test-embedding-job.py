import importlib.util
from pathlib import Path
from threading import Event
import unittest
from unittest.mock import Mock, patch


spec = importlib.util.spec_from_file_location("embedding_job", Path(__file__).with_name("run-manga-embedding-job.py"))
job = importlib.util.module_from_spec(spec)
spec.loader.exec_module(job)


class EmbeddingJobTests(unittest.TestCase):
    def test_deferral_diagnostics_report_current_and_required_headroom(self):
        with patch.object(job, "read_headroom", return_value=(910640, 0.2)):
            message = job.describe_headroom(job.MIN_AVAILABLE_KIB)
        self.assertIn("889 MiB (need 1536)", message)
        self.assertIn("0.20% (need < 1.00%)", message)

    def test_checks_available_ram_not_total_and_fails_closed_without_psi(self):
        quiet = "some avg10=0.10 avg60=0.04 avg300=0.00 total=1"
        busy = "some avg10=1.00 avg60=0.04 avg300=0.00 total=1"
        enough = "MemTotal: 8388608 kB\nMemAvailable: 1572864 kB"
        low = "MemTotal: 8388608 kB\nMemAvailable: 1572863 kB"
        self.assertTrue(job.can_start(enough, quiet))
        self.assertFalse(job.can_start(low, quiet))
        self.assertFalse(job.can_start(enough, busy))
        self.assertFalse(job.can_start(enough, ""))
        self.assertFalse(job.can_start("MemFree: 8388608 kB", quiet))

    def test_waits_if_pressure_rises_after_fetching_pending_titles(self):
        api = Mock(return_value={"items": [{}]})
        with patch.object(job, "host_has_headroom", side_effect=[True, False]), patch.object(job, "request", api):
            with patch.object(job, "encode") as encoder:
                self.assertEqual("waiting", job.run_batch("http://api", "secret", 1, Event()))
                encoder.assert_not_called()
        api.assert_called_once_with("http://api", "secret")

    def test_imports_completed_batch_and_checks_headroom_before_next(self):
        api = Mock(side_effect=[{"items": [{}]}, {"imported": 1, "staleOrMissing": 0, "invalid": 0}])
        stopped = Event()
        with patch.object(job, "host_has_headroom", side_effect=[True, True, False]), patch.object(job, "request", api):
            with patch.object(job, "encode", return_value=b"vectors") as encoder:
                self.assertEqual("processed", job.run_batch("http://api", "secret", 1, stopped))
                self.assertEqual("waiting", job.run_batch("http://api", "secret", 1, stopped))
                encoder.assert_called_once_with({"items": [{}]})
        self.assertEqual(b"vectors", api.call_args.args[-1])


if __name__ == "__main__":
    unittest.main()
