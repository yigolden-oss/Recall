"""Original, single-passage test documents. Keys are also filenames."""
DOCS = {
    "authentication": "Sessions expire after 30 minutes of inactivity. Sign in again to resume your work.",
    "reports": "Quarterly reports can be exported as spreadsheets from the Finance dashboard.",
    "retries": "Error E7319 indicates a temporary timeout. Retry the operation after five seconds.",
    "backups": "Snapshots run every night and are retained for seven days.",
    "media": "The maximum attachment size is 25 megabytes per message.",
    "refunds": "Unopened items can be returned for a full refund within 14 days of delivery.",
    "travel": "The airport shuttle leaves the main railway station every twenty minutes.",
    "service": "Support tickets marked P0 are acknowledged within 15 minutes, including weekends.",
    "build": "Release build RC921 contains a fix for the mobile login screen.",
    "address": "Our Hong Kong office is on the sixth floor of the Harbour Centre.",
    "accounts": "Passwords must include at least twelve characters and one digit.",
    "cache": "Use the refresh button to fetch the latest calendar events.",
    "parking": "Visitors can park on level B2 after registering their license plate at reception.",
    "localization": "The interface is available in Swedish, Italian and Japanese.",
    "meetings": "The conference room seats twelve guests and includes a projector.",
    "alerts": "Select quiet hours to mute notifications overnight.",
    "shipping": "Standard domestic orders arrive in three to five business days.",
    "desks": "Reserve a desk with the office app before your commute.",
    "printing": "The printer on the first floor supports double-sided color copies.",
    "welcome": "Activate your badge with the receptionist before entering the office.",
    "access": "New collaborators receive an invitation by email. The link is valid for 48 hours.",
    "storage": "The shared drive has a storage quota of 200 gigabytes per team.",
    "handbook": "Employee handbook revision HR404 was approved in September.",
    "migration": "Project ORION27 moves archived records to cold storage.",
}

# Disjoint question sets on the same small corpus. None denotes an unrelated query.
CALIBRATION = [
    ("E7319", "retries"), ("ORION27", "migration"),
    ("How long before an idle user is signed out?", "authentication"),
    ("When do my backup copies get deleted?", "backups"),
    ("Can I claim my money back after a week?", "refunds"),
    ("How big can an attached file be?", "media"),
    ("访客应该在哪里停车？", "parking"),
    ("Combien de personnes peuvent assister à une réunion ?", "meetings"),
    ("What do dolphins eat?", None), ("neutron star spectroscopy", None),
    ("如何种植番茄？", None), ("Which planet has the most moons?", None),
    ("classical piano sonatas", None), ("What is the capital of Peru?", None),
]

QUERIES = {
    "identifier": [("RC921", "build"), ("HR404", "handbook"), ("P0", "service"), ("B2", "parking")],
    "paraphrase": [
        ("When will I be logged out if I leave my computer?", "authentication"),
        ("How many days does it take to get a parcel?", "shipping"),
        ("Where do I catch a bus to the airport?", "travel"),
        ("Can I stop phone alerts while I sleep?", "alerts"),
    ],
    "cross-language": [
        ("密码需要多少个字符？", "accounts"),
        ("¿Cuánto dura el enlace de invitación?", "access"),
        ("Wie viel Speicherplatz hat ein Team?", "storage"),
        ("会議室には何人入れますか？", "meetings"),
    ],
    "unrelated": [
        ("volcanic eruptions", None), ("chocolate cake recipe", None),
        ("深海鱼类", None), ("solar eclipse observations", None),
    ],
}
