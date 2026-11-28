import http.server
import json
import tempfile
import threading
import unittest
from pathlib import Path

import mock_camera


class MockCameraTests(unittest.TestCase):
    def test_generate_jpeg_stdlib_landscape_and_portrait_magic_bytes(self):
        land, desc_l = mock_camera.create_mock_photo_bytes(1, "stand-a", "landscape", force_stdlib=True)
        port, desc_p = mock_camera.create_mock_photo_bytes(2, "stand-a", "portrait", force_stdlib=True)

        self.assertEqual(land[:3], b"\xff\xd8\xff")
        self.assertEqual(land[-2:], b"\xff\xd9")
        self.assertIn("1800x1200", desc_l)

        self.assertEqual(port[:3], b"\xff\xd8\xff")
        self.assertEqual(port[-2:], b"\xff\xd9")
        self.assertIn("1200x1800", desc_p)

    def test_generate_jpeg_stdlib_with_exif_orientation(self):
        data, desc = mock_camera.create_mock_photo_bytes(3, "stand-a", "exif-rotated", force_stdlib=True)
        self.assertEqual(data[:3], b"\xff\xd8\xff")
        self.assertEqual(data[-2:], b"\xff\xd9")
        self.assertIn(b"Exif\x00\x00", data)
        self.assertIn("exif-rotated-90cw", desc)

    def test_write_photo_atomic_leaves_no_part_file(self):
        with tempfile.TemporaryDirectory() as tmp:
            watch = Path(tmp) / "watch"
            payload, _ = mock_camera.create_mock_photo_bytes(1, "stand-a", "landscape", force_stdlib=True)
            dest = mock_camera.write_photo_to_watch(watch, "shot1.jpg", payload)

            self.assertTrue(dest.exists())
            self.assertEqual(dest.read_bytes(), payload)
            self.assertEqual([p.name for p in watch.iterdir()], ["shot1.jpg"])

    def test_write_photo_slow_write_writes_exact_bytes(self):
        with tempfile.TemporaryDirectory() as tmp:
            watch = Path(tmp) / "watch"
            payload, _ = mock_camera.create_mock_photo_bytes(1, "stand-a", "landscape", force_stdlib=True)
            dest = mock_camera.write_photo_to_watch(watch, "slow.jpg", payload, slow_write_ms=25)

            self.assertTrue(dest.exists())
            self.assertEqual(dest.read_bytes(), payload)

    def test_verify_ingestion_valid_end_to_end_with_mock_api(self):
        jpeg_bytes, _ = mock_camera.create_mock_photo_bytes(1, "stand-a", "landscape", force_stdlib=True)

        with tempfile.TemporaryDirectory() as tmp:
            capture = Path(tmp)
            watch = capture / "watch"
            processed = capture / "processed"
            failed = capture / "failed"
            watch.mkdir()
            processed.mkdir()
            failed.mkdir()

            class Handler(http.server.BaseHTTPRequestHandler):
                def log_message(self, format, *args):  # noqa: A002
                    pass

                def do_GET(self):
                    if self.path.startswith("/api/photos"):
                        port_num = self.server.server_address[1]
                        body = json.dumps(
                            {
                                "photos": [
                                    {
                                        "key": "low/stand-a_20261128_test.jpg",
                                        "url": f"http://127.0.0.1:{port_num}/photostand/low/stand-a_20261128_test.jpg",
                                    }
                                ],
                                "total": 1,
                            }
                        ).encode("utf-8")
                        self.send_response(200)
                        self.send_header("Content-Type", "application/json")
                        self.end_headers()
                        self.wfile.write(body)
                    elif self.path.startswith("/photostand/"):
                        self.send_response(200)
                        self.send_header("Content-Type", "image/jpeg")
                        self.end_headers()
                        self.wfile.write(jpeg_bytes)
                    else:
                        self.send_response(404)
                        self.end_headers()

            server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
            t_srv = threading.Thread(target=server.serve_forever, daemon=True)
            t_srv.start()

            try:
                api_url = f"http://127.0.0.1:{server.server_address[1]}/api"
                filename = "MOCK_CAM_stand-a_001.jpg"
                (watch / filename).write_bytes(jpeg_bytes)

                # Simulate IngestSvc moving the file from watch/ to processed/
                def simulate_ingest():
                    (watch / filename).rename(processed / filename)

                threading.Timer(0.1, simulate_ingest).start()

                ok = mock_camera.verify_ingestion(
                    capture_dir=capture,
                    filename=filename,
                    expect_failed=False,
                    existing_processed=set(),
                    existing_failed=set(),
                    api_url=api_url,
                    before_api_keys=set(),
                    timeout_s=5.0,
                )
                self.assertTrue(ok)
            finally:
                server.shutdown()
                server.server_close()

    def test_verify_ingestion_corrupt_expects_failed_directory(self):
        with tempfile.TemporaryDirectory() as tmp:
            capture = Path(tmp)
            watch = capture / "watch"
            processed = capture / "processed"
            failed = capture / "failed"
            watch.mkdir()
            processed.mkdir()
            failed.mkdir()

            filename = "MOCK_CORRUPT_stand-a_001.jpg"
            (watch / filename).write_bytes(b"corrupt")
            threading.Timer(0.1, lambda: (watch / filename).rename(failed / filename)).start()

            ok = mock_camera.verify_ingestion(
                capture_dir=capture,
                filename=filename,
                expect_failed=True,
                existing_processed=set(),
                existing_failed=set(),
                api_url=None,
                before_api_keys=None,
                timeout_s=5.0,
            )
            self.assertTrue(ok)


if __name__ == "__main__":
    unittest.main()
