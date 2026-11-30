"""Current Toronto library time; sample demo dates belong to each demo case."""
from datetime import datetime
from zoneinfo import ZoneInfo


def library_now():
    return datetime.now(ZoneInfo('America/Toronto'))
