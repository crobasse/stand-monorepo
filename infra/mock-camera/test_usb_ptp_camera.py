import struct
import unittest

import usb_ptp_camera as ptp


class FunctionFsDescriptorTests(unittest.TestCase):
    def test_v2_descriptors_header_and_still_image_class(self):
        blob = ptp.build_functionfs_descriptors_v2()
        magic, total_len, flags, fs_cnt, hs_cnt, ss_cnt = struct.unpack("<IIIIII", blob[:24])

        self.assertEqual(magic, ptp.FUNCTIONFS_DESCRIPTORS_MAGIC_V2)
        self.assertEqual(total_len, len(blob))
        self.assertEqual(
            flags,
            ptp.FUNCTIONFS_HAS_FS_DESC | ptp.FUNCTIONFS_HAS_HS_DESC | ptp.FUNCTIONFS_HAS_SS_DESC,
        )
        self.assertEqual((fs_cnt, hs_cnt, ss_cnt), (4, 4, 7))

        # First descriptor after 24-byte header is the FS interface descriptor (9 bytes)
        iface = struct.unpack("<BBBBBBBBB", blob[24:33])
        self.assertEqual(iface[0], 9)
        self.assertEqual(iface[1], ptp.USB_DT_INTERFACE)
        self.assertEqual(iface[4], 3)  # 3 endpoints
        self.assertEqual(iface[5], ptp.USB_CLASS_STILL_IMAGE)  # 0x06
        self.assertEqual(iface[6], ptp.USB_SUBCLASS_STILL_IMAGE)  # 0x01
        self.assertEqual(iface[7], ptp.USB_PROTOCOL_PTP)  # 0x01

    def test_strings_header_layout(self):
        blob = ptp.build_functionfs_strings("PTP")
        magic, total_len, str_cnt, lang_cnt = struct.unpack("<IIII", blob[:16])
        self.assertEqual(magic, ptp.FUNCTIONFS_STRINGS_MAGIC)
        self.assertEqual(total_len, len(blob))
        self.assertEqual((str_cnt, lang_cnt), (1, 1))
        self.assertEqual(struct.unpack("<H", blob[16:18])[0], 0x0409)
        self.assertEqual(blob[18:], b"PTP\x00")

    def test_parse_functionfs_setup_event(self):
        raw = struct.pack("<BBHHHB3x", 0xA1, ptp.SIC_REQ_GET_DEVICE_STATUS, 0, 0, 4, ptp.FUNCTIONFS_SETUP)
        ev_type, req_type, req, val, idx, length = ptp.parse_functionfs_event(raw)
        self.assertEqual(ev_type, ptp.FUNCTIONFS_SETUP)
        self.assertEqual(req_type, 0xA1)
        self.assertEqual(req, ptp.SIC_REQ_GET_DEVICE_STATUS)
        self.assertEqual((val, idx, length), (0, 0, 4))


class PtpResponderProtocolTests(unittest.TestCase):
    def _unpack_resp(self, raw: bytes) -> tuple[int, int, tuple[int, ...]]:
        length, ctype, code, tx_id = struct.unpack("<IHHI", raw[:12])
        self.assertEqual(ctype, ptp.PTP_CONTAINER_RESPONSE)
        self.assertEqual(length, len(raw))
        n_params = (len(raw) - 12) // 4
        params = struct.unpack(f"<{n_params}I", raw[12:]) if n_params else ()
        return code, tx_id, params

    def test_full_ptp_capture_download_delete_flow(self):
        cam = ptp.PtpResponder(stand_id="stand-a", orientation="landscape", force_stdlib=True)

        # 1. GetDeviceInfo works before session open
        data, resp, events = cam.handle_command(
            ptp.pack_ptp_params(ptp.PTP_CONTAINER_COMMAND, ptp.PTP_OC_GET_DEVICE_INFO, 0)
        )
        self.assertIsNotNone(data)
        self.assertEqual(events, [])
        code, tx, _ = self._unpack_resp(resp)
        self.assertEqual((code, tx), (ptp.PTP_RC_OK, 0))
        self.assertIn("Photo Stand Virtual Camera".encode("utf-16-le"), data)

        # 2. Accessing storage before OpenSession returns SessionNotOpen
        _, resp, _ = cam.handle_command(
            ptp.pack_ptp_params(ptp.PTP_CONTAINER_COMMAND, ptp.PTP_OC_GET_STORAGE_IDS, 1)
        )
        self.assertEqual(self._unpack_resp(resp)[0], ptp.PTP_RC_SESSION_NOT_OPEN)

        # 3. OpenSession
        _, resp, _ = cam.handle_command(
            ptp.pack_ptp_params(ptp.PTP_CONTAINER_COMMAND, ptp.PTP_OC_OPEN_SESSION, 2, 1)
        )
        self.assertEqual(self._unpack_resp(resp)[0], ptp.PTP_RC_OK)
        self.assertTrue(cam.session_open)

        # 4. GetStorageIDs & GetStorageInfo
        data, resp, _ = cam.handle_command(
            ptp.pack_ptp_params(ptp.PTP_CONTAINER_COMMAND, ptp.PTP_OC_GET_STORAGE_IDS, 3)
        )
        self.assertEqual(self._unpack_resp(resp)[0], ptp.PTP_RC_OK)
        self.assertEqual(struct.unpack("<II", data[12:]), (1, ptp.PTP_STORAGE_ID))

        data, resp, _ = cam.handle_command(
            ptp.pack_ptp_params(ptp.PTP_CONTAINER_COMMAND, ptp.PTP_OC_GET_STORAGE_INFO, 4, ptp.PTP_STORAGE_ID)
        )
        self.assertEqual(self._unpack_resp(resp)[0], ptp.PTP_RC_OK)
        self.assertIn("PHOTOSTAND".encode("utf-16-le"), data)

        # 5. InitiateCapture produces ObjectAdded + CaptureComplete events
        _, resp, events = cam.handle_command(
            ptp.pack_ptp_params(ptp.PTP_CONTAINER_COMMAND, ptp.PTP_OC_INITIATE_CAPTURE, 5, 0, 0)
        )
        self.assertEqual(self._unpack_resp(resp)[0], ptp.PTP_RC_OK)
        self.assertEqual(len(events), 2)
        ev1_len, ev1_type, ev1_code, ev1_tx, handle = struct.unpack("<IHHII", events[0])
        self.assertEqual((ev1_len, ev1_type, ev1_code, ev1_tx, handle), (16, ptp.PTP_CONTAINER_EVENT, ptp.PTP_EC_OBJECT_ADDED, 5, 1))
        _, ev2_type, ev2_code, ev2_tx = struct.unpack("<IHHI", events[1])
        self.assertEqual((ev2_type, ev2_code, ev2_tx), (ptp.PTP_CONTAINER_EVENT, ptp.PTP_EC_CAPTURE_COMPLETE, 5))

        # 6. GetObjectHandles returns [1]
        data, resp, _ = cam.handle_command(
            ptp.pack_ptp_params(ptp.PTP_CONTAINER_COMMAND, ptp.PTP_OC_GET_OBJECT_HANDLES, 6, ptp.PTP_STORAGE_ID, 0, 0xFFFFFFFF)
        )
        self.assertEqual(self._unpack_resp(resp)[0], ptp.PTP_RC_OK)
        self.assertEqual(struct.unpack("<II", data[12:]), (1, 1))

        # 7. GetObjectInfo returns valid EXIF/JPEG metadata
        data, resp, _ = cam.handle_command(
            ptp.pack_ptp_params(ptp.PTP_CONTAINER_COMMAND, ptp.PTP_OC_GET_OBJECT_INFO, 7, 1)
        )
        self.assertEqual(self._unpack_resp(resp)[0], ptp.PTP_RC_OK)
        storage_id, obj_fmt = struct.unpack("<IH", data[12:18])
        self.assertEqual((storage_id, obj_fmt), (ptp.PTP_STORAGE_ID, ptp.PTP_OFC_EXIF_JPEG))

        # 8. GetObject returns complete valid JPEG payload
        data, resp, _ = cam.handle_command(
            ptp.pack_ptp_params(ptp.PTP_CONTAINER_COMMAND, ptp.PTP_OC_GET_OBJECT, 8, 1)
        )
        self.assertEqual(self._unpack_resp(resp)[0], ptp.PTP_RC_OK)
        jpeg = data[12:]
        self.assertEqual(jpeg[:3], b"\xff\xd8\xff")
        self.assertEqual(jpeg[-2:], b"\xff\xd9")

        # 9. GetPartialObject slices properly
        data, resp, _ = cam.handle_command(
            ptp.pack_ptp_params(ptp.PTP_CONTAINER_COMMAND, ptp.PTP_OC_GET_PARTIAL_OBJECT, 9, 1, 0, 16)
        )
        code, _, params = self._unpack_resp(resp)
        self.assertEqual((code, params), (ptp.PTP_RC_OK, (16,)))
        self.assertEqual(data[12:], jpeg[:16])

        # 10. DeleteObject removes photo from SD
        _, resp, _ = cam.handle_command(
            ptp.pack_ptp_params(ptp.PTP_CONTAINER_COMMAND, ptp.PTP_OC_DELETE_OBJECT, 10, 1)
        )
        self.assertEqual(self._unpack_resp(resp)[0], ptp.PTP_RC_OK)

        _, resp, _ = cam.handle_command(
            ptp.pack_ptp_params(ptp.PTP_CONTAINER_COMMAND, ptp.PTP_OC_GET_NUM_OBJECTS, 11, ptp.PTP_STORAGE_ID, 0, 0)
        )
        self.assertEqual(self._unpack_resp(resp)[2], (0,))

        # 11. CloseSession
        _, resp, _ = cam.handle_command(
            ptp.pack_ptp_params(ptp.PTP_CONTAINER_COMMAND, ptp.PTP_OC_CLOSE_SESSION, 12)
        )
        self.assertEqual(self._unpack_resp(resp)[0], ptp.PTP_RC_OK)
        self.assertFalse(cam.session_open)


if __name__ == "__main__":
    unittest.main()
