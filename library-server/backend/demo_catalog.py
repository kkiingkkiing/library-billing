"""Extra demo books. Synthetic ISBN-like IDs identify fixtures, not real editions."""
from contextlib import closing
from backend.database import get_db_connection


def seed_demo_catalog():
    books = [('Pride and Prejudice', 'Jane Austen'), ('The Secret Garden', 'Frances Hodgson Burnett'),
             ('Little Women', 'Louisa May Alcott'), ('Moby-Dick', 'Herman Melville'),
             ('Jane Eyre', 'Charlotte Brontë'), ('The Picture of Dorian Gray', 'Oscar Wilde'),
             ('A Room of One’s Own', 'Virginia Woolf'), ('The Adventures of Sherlock Holmes', 'Arthur Conan Doyle'),
             ('Alice’s Adventures in Wonderland', 'Lewis Carroll')]
    with closing(get_db_connection()) as conn, conn:
        for index, (title, author) in enumerate(books, 1):
            conn.execute('INSERT OR IGNORE INTO books(title,author,isbn,total_copies,available_copies) VALUES(?,?,?,?,?)',
                         (title, author, f'990000000{index:04d}', 3, 3))

        # Fictional titles/authors for browsing and pagination demonstrations.
        themes = ['Ocean', 'Forest', 'Space', 'City', 'Mountain', 'River']
        stories = ['Stories', 'Journey', 'Letters', 'Dreams', 'Secrets',
                   'Adventures', 'Memories', 'Discovery', 'Days', 'Nights']
        authors = ['Alex Morgan', 'Jamie Park', 'Taylor Reed', 'Robin Lee', 'Casey Kim']
        for theme_index, theme in enumerate(themes):
            for story_index, story in enumerate(stories):
                index = theme_index * len(stories) + story_index
                conn.execute('INSERT OR IGNORE INTO books(title,author,isbn,total_copies,available_copies) VALUES(?,?,?,?,?)',
                             (f'{theme} {story}', authors[index % len(authors)],
                              f'DEMO-BROWSE-{index + 1:03d}', 3, 3))
